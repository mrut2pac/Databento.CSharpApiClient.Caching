using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive.DbnPack;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.Caching.Logging;
using Databento.CSharpApiClient.DataModel;

using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace Databento.CSharpApiClient.Caching.Archive
{
    /// <summary>
    /// Answers symbol-days from the current version of their group and month: its newest full file overlaid by the highest generation of that file's delta, the delta winning a day both list.
    /// A published file never changes, so the indexes of recent versions are kept, the least recently used dropped beyond the memory budget, and a read parses no footer.
    /// The files themselves are kept open apart, in <see cref="OpenArchiveFiles"/>, each shared by the reads of it and closed only once they are done.
    /// A file whose contents cannot be read is reported once a day and left out, never touched; a read the disk fails is tried once more, then thrown.
    /// </summary>
    internal sealed class ArchiveCatalog : IDisposable
    {
        /// <summary>
        /// How many times a read lists a month folder's archive files: once, and once more when a listed file is gone. The compactor publishes the next version before it retires a file,
        /// so the second listing finds it; only another compaction finished between that listing and the open would need a third, and compactions take the root's lock and seconds each,
        /// against the milliseconds between the two.
        /// </summary>
        private const int MaxListingAttempts = 2;

        /// <summary>
        /// How long an unreadable file is left out without reading it again, so a run asking for its days does not parse it each time, while one repaired in place is served again soon after
        /// </summary>
        public static readonly TimeSpan UnreadableRecheckInterval = TimeSpan.FromMinutes(10);

        private readonly TimeProvider clock;

        /// <summary>
        /// Told of each unreadable file once per UTC day, as the file stood when it failed
        /// </summary>
        private readonly Action<string, Exception> reportUnreadable;

        private readonly ILogger logger;

        /// <summary>
        /// Bytes of heap the indexes of the versions kept may take, by their estimate; the least recently used versions are dropped beyond it
        /// </summary>
        private readonly long memoryBudgetBytes;

        /// <summary>
        /// How many of a day's slices one read of a DbnPack file decodes at once
        /// </summary>
        private readonly int maxSliceDecodesPerRead;

        /// <summary>
        /// Gets how many of a day's slices one read decodes at once, of a DbnPack file or an order-book day file.
        /// </summary>
        public int MaxSliceDecodesPerRead => this.maxSliceDecodesPerRead;

        /// <summary>
        /// The indexes of the version last found for each folder and file name prefix; a version with other files, a new delta generation among them, replaces it
        /// </summary>
        private readonly ConcurrentDictionary<string, IndexedVersion> versionsByPrefix = new(StringComparer.Ordinal);

        /// <summary>
        /// Taken to change <see cref="versionsByPrefix"/>
        /// </summary>
        private readonly object versionsLock = new();

        /// <summary>
        /// Each unreadable file as it was found, when it was last found so, and the UTC day it was reported on
        /// </summary>
        private readonly ConcurrentDictionary<string, UnreadableFile> unreadableFiles = new(StringComparer.Ordinal);

        /// <summary>
        /// The archive files kept open, apart from their indexes
        /// </summary>
        private readonly OpenArchiveFiles openFiles;

        /// <summary>
        /// The sequence number of the last version use, so the least recently used one can be told apart
        /// </summary>
        private long useSequence;

        /// <summary>
        /// Set once the catalog is disposed: no file is opened for a version after it
        /// </summary>
        private bool disposed;

        /// <summary>
        /// Files opened since the catalog was created, for <see cref="TotalFilesOpened"/>
        /// </summary>
        private int totalFilesOpened;

        /// <summary>
        /// Indexes read since the catalog was created, for <see cref="TotalIndexesRead"/>
        /// </summary>
        private int totalIndexesRead;

        /// <param name="clock">Decides when an unreadable file is tried again, paces the tries of a file another handle holds (<see cref="HeldFileRetry"/>), and runs the close of idle files</param>
        /// <param name="reportUnreadable">Told of each unreadable file once per UTC day</param>
        /// <param name="logger">Told of each symbol-day served</param>
        /// <param name="memoryBudgetBytes">Bytes of heap the indexes kept may take; the version read last is kept even when it alone takes more</param>
        /// <param name="maxSliceDecodesPerRead">How many of a day's slices one read of a DbnPack file decodes at once; <c>null</c> for the client's default</param>
        /// <param name="openParquetFileMemoryBudgetBytes">Bytes of heap the open Parquet files may keep, their footers and last decoded row groups;
        /// the least recently used are closed beyond it</param>
        /// <param name="maxOpenFiles">The most archive files kept open</param>
        public ArchiveCatalog(
            TimeProvider clock,
            Action<string, Exception> reportUnreadable,
            ILogger logger,
            long memoryBudgetBytes,
            int? maxSliceDecodesPerRead = null,
            long openParquetFileMemoryBudgetBytes = CachedDatabentoClientOptions.DefaultOpenParquetFileMemoryBudget,
            int maxOpenFiles = OpenArchiveFiles.DefaultMaxOpenFiles)
        {
            ArgumentNullException.ThrowIfNull(clock);
            ArgumentNullException.ThrowIfNull(reportUnreadable);
            ArgumentNullException.ThrowIfNull(logger);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(memoryBudgetBytes);

            this.clock = clock;
            this.reportUnreadable = reportUnreadable;
            this.logger = logger;
            this.memoryBudgetBytes = memoryBudgetBytes;
            this.maxSliceDecodesPerRead = maxSliceDecodesPerRead ?? CachedDatabentoClientOptions.DefaultMaxSliceDecodesPerRead;
            this.openFiles = new OpenArchiveFiles(clock, maxOpenFiles, openParquetFileMemoryBudgetBytes);
        }

        /// <summary>
        /// Gets how many archive files are open, so a test can tell a file is closed.
        /// </summary>
        internal int OpenFileCount => this.openFiles.OpenFileCount;

        /// <summary>
        /// Gets how many times a file was opened, for its index or for a read, so a test can tell which files a read found still open.
        /// </summary>
        internal int TotalFilesOpened => Volatile.Read(ref this.totalFilesOpened);

        /// <summary>
        /// Gets how many times an index was read, so a test can tell which indexes a read found still kept.
        /// </summary>
        internal int TotalIndexesRead => Volatile.Read(ref this.totalIndexesRead);

        /// <summary>
        /// Gets about how many bytes of heap the indexes kept take, by their estimate.
        /// </summary>
        internal long HeldIndexMemoryBytes => this.versionsByPrefix.Values.Sum(version => version.EstimatedMemoryBytes);

        /// <summary>
        /// Reads a symbol-day from the current version in its month folder
        /// </summary>
        /// <typeparam name="TSource">Record interface</typeparam>
        /// <typeparam name="TRecord">Record type a read returns</typeparam>
        /// <param name="dayFileFormat">The schema's day files, which say how its records are read in each archive format</param>
        /// <param name="folder">Month folder of the day, its archive files as listed; listed again when one of them is gone</param>
        /// <param name="symbol">Databento raw symbol</param>
        /// <param name="date">UTC day, in the folder's month</param>
        /// <param name="logServed">Whether the file the day was served from is logged</param>
        /// <param name="range">The time range wanted, or <c>null</c> for the whole day: a file read in slices then returns the records of the slices the range covers,
        /// every record of the range among them</param>
        /// <param name="cancellationToken">Cancellation token, which ends a wait for a file another handle holds</param>
        /// <returns>The day's records, empty for a day archived as empty, or <c>null</c> when no readable archive file lists the day</returns>
        /// <exception cref="IOException">A file of the version is still held by another handle after the tries of <see cref="HeldFileRetry"/>, or reading the day failed on the disk twice,
        /// the file opened again for the second try</exception>
        public async Task<TRecord[]> ReadSymbolDayAsync<TSource, TRecord>(
            DayFileFormat<TSource, TRecord> dayFileFormat,
            CacheMonthFolder folder,
            string symbol,
            DateTime date,
            bool logServed = true,
            ArchiveTimeRange? range = null,
            CancellationToken cancellationToken = default)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            ArgumentNullException.ThrowIfNull(dayFileFormat);
            ArgumentNullException.ThrowIfNull(folder);

            string prefix = ArchiveFileName.GetSearchPrefix(folder.Dataset, folder.Schema, ArchiveGroup.Of(folder.Dataset, symbol), folder.Year, folder.Month, folder.Cutoff);

            for(int attempt = 0; attempt < MaxListingAttempts; ++attempt)
            {
                IndexedArchiveFile file = null;
                TRecord[] records;
                try
                {
                    IndexedVersion version = await this.FindVersionAsync(dayFileFormat, folder, prefix, cancellationToken).ConfigureAwait(false);
                    if(version == null)
                    {
                        return null;
                    }

                    file = version.Locate(symbol, date.Day, out ArchiveDayLocation location);
                    if(file == null)
                    {
                        return null;
                    }

                    if(location.RecordCount == 0)
                    {
                        records = Array.Empty<TRecord>();
                    }
                    else
                    {
                        records = await this.ReadAsync(dayFileFormat, file, symbol, date, range, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch(Exception ex) when(IsRetired(ex))
                {
                    // listed here, in the catch, so a folder that cannot be listed fails the read rather than reading as not cached
                    folder.DropListing();
                    _ = folder.ArchiveFiles;
                    continue;
                }
                catch(Exception ex) when(file != null && IsBadContent(ex))
                {
                    await this.MarkUnreadableAsync(folder.DirectoryPath, prefix, file.FilePath, file.Stamp, ex).ConfigureAwait(false);
                    return null;
                }
                catch(Exception ex) when(file == null && IsUnreadable(ex))
                {
                    // a file of the version could not even be looked at, such as a share gone: not cached for this read
                    return null;
                }

                // logged once the read is done, apart from its failures
                if(records != null && logServed)
                {
                    this.logger.ServedFromArchive(symbol, date, folder.Schema, Path.GetFileName(file.FilePath), records.Length);
                }

                return records;
            }

            return null;
        }

        /// <summary>
        /// Opens a symbol-day of the current version in its month folder for a read a slice at a time: a DbnPack file's day a slice at a time, a Parquet file's whole, as it keeps a day.
        /// The file is rented until the slices are disposed, so a compaction that retires it meanwhile leaves the read whole. A slice that does not decode throws as it is read.
        /// </summary>
        /// <typeparam name="TSource">Record interface</typeparam>
        /// <typeparam name="TRecord">Record type a read returns</typeparam>
        /// <param name="dayFileFormat">The schema's day files, which say how its records are read in each archive format</param>
        /// <param name="folder">Month folder of the day, its archive files as listed; listed again when one of them is gone</param>
        /// <param name="symbol">Databento raw symbol</param>
        /// <param name="date">UTC day, in the folder's month</param>
        /// <param name="range">The time range wanted, or <c>null</c> for the whole day, as <see cref="ReadSymbolDayAsync"/> takes it</param>
        /// <param name="cancellationToken">Cancellation token, which the slices are read under too</param>
        /// <param name="logServed">Whether the file the day is served from is logged</param>
        /// <returns>The day's slices, or <c>null</c> when no readable archive file lists the day</returns>
        /// <exception cref="IOException">A file of the version is still held by another handle after the tries of <see cref="HeldFileRetry"/></exception>
        public async Task<CachedDaySlices<TRecord>> OpenSymbolDaySlicesAsync<TSource, TRecord>(
            DayFileFormat<TSource, TRecord> dayFileFormat,
            CacheMonthFolder folder,
            string symbol,
            DateTime date,
            ArchiveTimeRange? range,
            CancellationToken cancellationToken,
            bool logServed = true)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            ArgumentNullException.ThrowIfNull(dayFileFormat);
            ArgumentNullException.ThrowIfNull(folder);

            string prefix = ArchiveFileName.GetSearchPrefix(folder.Dataset, folder.Schema, ArchiveGroup.Of(folder.Dataset, symbol), folder.Year, folder.Month, folder.Cutoff);
            for(int attempt = 0; attempt < MaxListingAttempts; ++attempt)
            {
                IndexedArchiveFile file = null;
                try
                {
                    IndexedVersion version = await this.FindVersionAsync(dayFileFormat, folder, prefix, cancellationToken).ConfigureAwait(false);
                    if(version == null)
                    {
                        return null;
                    }

                    file = version.Locate(symbol, date.Day, out ArchiveDayLocation location);
                    if(file == null)
                    {
                        return null;
                    }

                    CachedDaySlices<TRecord> slices = location.RecordCount == 0
                        ? CachedDaySlices<TRecord>.Empty()
                        : await this.OpenSlicesAsync(dayFileFormat, file, symbol, date, range, location.RecordCount, cancellationToken).ConfigureAwait(false);
                    if(logServed)
                    {
                        this.logger.ServedFromArchive(symbol, date, folder.Schema, Path.GetFileName(file.FilePath), location.RecordCount);
                    }

                    return slices;
                }
                catch(Exception ex) when(IsRetired(ex))
                {
                    folder.DropListing();
                    _ = folder.ArchiveFiles;
                }
                catch(Exception ex) when(file != null && IsBadContent(ex))
                {
                    await this.MarkUnreadableAsync(folder.DirectoryPath, prefix, file.FilePath, file.Stamp, ex).ConfigureAwait(false);
                    return null;
                }
                catch(Exception ex) when(file == null && IsUnreadable(ex))
                {
                    return null;
                }
            }

            return null;
        }

        /// <summary>
        /// Tells whether the current version in a symbol-day's month folder lists the day, from its index alone
        /// </summary>
        /// <typeparam name="TSource">Record interface</typeparam>
        /// <typeparam name="TRecord">Record type a read returns</typeparam>
        /// <param name="dayFileFormat">The schema's day files, which say how its records are read in each archive format</param>
        /// <param name="folder">Month folder of the day, its archive files as listed; listed again when one of them is gone</param>
        /// <param name="symbol">Databento raw symbol</param>
        /// <param name="date">UTC day, in the folder's month</param>
        /// <param name="strict">Whether a file of the version that cannot be read throws, rather than counting as not listing the day</param>
        /// <returns><c>true</c> when a readable archive file lists the day, empty or not</returns>
        /// <exception cref="InvalidDataException">Strict, and a file of the version cannot be read</exception>
        /// <exception cref="IOException">A file of the version is still held by another handle after the tries of <see cref="HeldFileRetry"/>, strict or not: the file is whole,
        /// so whether it lists the day is unknown, not no</exception>
        public async Task<bool> ContainsSymbolDayAsync<TSource, TRecord>(DayFileFormat<TSource, TRecord> dayFileFormat, CacheMonthFolder folder, string symbol, DateTime date, bool strict)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            ArgumentNullException.ThrowIfNull(dayFileFormat);
            ArgumentNullException.ThrowIfNull(folder);

            string prefix = ArchiveFileName.GetSearchPrefix(folder.Dataset, folder.Schema, ArchiveGroup.Of(folder.Dataset, symbol), folder.Year, folder.Month, folder.Cutoff);
            for(int attempt = 0; attempt < MaxListingAttempts; ++attempt)
            {
                try
                {
                    IndexedVersion version = await this.FindVersionAsync(dayFileFormat, folder, prefix, CancellationToken.None).ConfigureAwait(false);
                    if(version?.Locate(symbol, date.Day, out _) != null)
                    {
                        return true;
                    }

                    ArchiveVersion current = ArchiveFileName.FindCurrentVersion(folder.ArchiveFiles, prefix);
                    if(strict && current != null && (version == null || version.Files.Count != current.Paths.Count))
                    {
                        throw new InvalidDataException(Invariant($"An archive file of {Path.Combine(folder.DirectoryPath, prefix)}* cannot be read, so whether it ")
                            + Invariant($"holds {symbol} {date:yyyy-MM-dd} is unknown."));
                    }

                    return false;
                }
                catch(Exception ex) when(IsRetired(ex))
                {
                    folder.DropListing();
                    _ = folder.ArchiveFiles;
                }
                catch(Exception ex) when(!strict && IsUnreadable(ex))
                {
                    return false;
                }
            }

            return false;
        }

        /// <summary>
        /// Drops every index kept and lets go of every open file, which closes once the reads under way are done
        /// </summary>
        public void Dispose()
        {
            lock(this.versionsLock)
            {
                this.disposed = true;
                this.versionsByPrefix.Clear();
            }

            this.openFiles.Dispose();
        }

        private static bool IsRetired(Exception ex)
        {
            return ex is FileNotFoundException || ex is DirectoryNotFoundException;
        }

        /// <summary>
        /// Tells whether a failure is the file's: its contents, or the disk under it. Anything else is a fault in this code and reaches the caller, rather than having a good file reported
        /// as bad and its days paid for again; so does a file another process still holds after the tries of <see cref="HeldFileRetry"/>, which is whole, only out of reach for now.
        /// </summary>
        private static bool IsUnreadable(Exception ex)
        {
            return ex is InvalidDataException || (ex is IOException && !IsRetired(ex) && !HeldFileRetry.IsSharingViolation(ex)) || ex is UnauthorizedAccessException;
        }

        /// <summary>
        /// Tells whether a read of an open file failed on what the file holds: blocks or rows that do not decode, or a file cut short. Only such a failure marks a file unreadable once it is open;
        /// any other is the disk's or the handle's, or a fault, and reaches the caller.
        /// </summary>
        internal static bool IsBadContent(Exception ex)
        {
            return ex is InvalidDataException || ex is EndOfStreamException;
        }

        /// <summary>
        /// Tells whether a read of an open file failed on the disk or its handle rather than on the file, so it is worth trying once more on the file opened again
        /// </summary>
        internal static bool IsDiskFailure(Exception ex)
        {
            return ex is IOException && !IsBadContent(ex) && !IsRetired(ex);
        }

        /// <summary>
        /// Gets the size and last write time of a file, which tell a file restored under the same name from the one read before
        /// </summary>
        /// <exception cref="FileNotFoundException">The file is gone</exception>
        private static FileStamp GetStamp(string path)
        {
            FileInfo file = new(path);
            return new FileStamp(file.Length, file.LastWriteTimeUtc);
        }

        /// <summary>
        /// Reads a symbol-day from the file kept open for its path, opening it when none is. A read the disk fails lets go of the file and is tried once more on the file opened again;
        /// a second failure is thrown, since answering the day as not cached would download it again.
        /// </summary>
        private async Task<TRecord[]> ReadAsync<TSource, TRecord>(
            DayFileFormat<TSource, TRecord> dayFileFormat,
            IndexedArchiveFile file,
            string symbol,
            DateTime date,
            ArchiveTimeRange? range,
            CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            for(int attempt = 1; ; ++attempt)
            {
                OpenArchiveFile openFile = await this.openFiles.RentAsync(file.FilePath, () => this.OpenAsync(dayFileFormat, file, cancellationToken)).ConfigureAwait(false);
                try
                {
                    IArchiveFileReader<TRecord> reader = openFile.Resource is DbnPackFileHandle dbnPackFileHandle
                        ? DbnPackArchiveReader<TSource, TRecord>.Over(dbnPackFileHandle, file.DbnPackIndex, file.Index, dayFileFormat, this.maxSliceDecodesPerRead)
                        : (IArchiveFileReader<TRecord>)openFile.Resource;
                    return await reader.ReadSymbolDayAsync(symbol, date, range).ConfigureAwait(false);
                }
                catch(Exception ex) when(attempt == 1 && IsDiskFailure(ex))
                {
                    await this.openFiles.DropAsync(openFile).ConfigureAwait(false);
                }
                finally
                {
                    await openFile.ReturnAsync().ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Rents the file kept open for a symbol-day, opening it when none is, and reads the day from it a slice at a time; the file is returned once the slices are disposed
        /// </summary>
        private async Task<CachedDaySlices<TRecord>> OpenSlicesAsync<TSource, TRecord>(
            DayFileFormat<TSource, TRecord> dayFileFormat,
            IndexedArchiveFile file,
            string symbol,
            DateTime date,
            ArchiveTimeRange? range,
            int recordCount,
            CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            OpenArchiveFile openFile = await this.openFiles.RentAsync(file.FilePath, () => this.OpenAsync(dayFileFormat, file, cancellationToken)).ConfigureAwait(false);
            try
            {
                if(openFile.Resource is DbnPackFileHandle dbnPackFileHandle)
                {
                    DbnPackArchiveReader<TSource, TRecord> reader = DbnPackArchiveReader<TSource, TRecord>.Over(
                        dbnPackFileHandle,
                        file.DbnPackIndex,
                        file.Index,
                        dayFileFormat,
                        this.maxSliceDecodesPerRead);
                    return new CachedDaySlices<TRecord>(
                        reader.ReadSymbolDaySlicesAsync(symbol, date, range, cancellationToken),
                        recordCount,
                        async () =>
                        {
                            // the reader's own view of the handle; the handle stays the catalog's
                            await reader.DisposeAsync().ConfigureAwait(false);
                            await openFile.ReturnAsync().ConfigureAwait(false);
                        });
                }

                IArchiveFileReader<TRecord> wholeDayReader = (IArchiveFileReader<TRecord>)openFile.Resource;
                return new CachedDaySlices<TRecord>(
                    CachedDaySlices<TRecord>.OneSliceAsync(() => wholeDayReader.ReadSymbolDayAsync(symbol, date, range)),
                    recordCount,
                    openFile.ReturnAsync);
            }
            catch
            {
                await openFile.ReturnAsync().ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>
        /// Opens a file whose index is kept, for reads: the handle alone for a DbnPack file, the Parquet reader for a Parquet file
        /// </summary>
        /// <exception cref="FileNotFoundException">The file is gone</exception>
        private async Task<IArchiveFileResource> OpenAsync<TSource, TRecord>(DayFileFormat<TSource, TRecord> dayFileFormat, IndexedArchiveFile file, CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            Interlocked.Increment(ref this.totalFilesOpened);
            if(file.DbnPackIndex != null)
            {
                return await HeldFileRetry.RunAsync(() => Task.FromResult(DbnPackFileHandle.Open(file.FilePath)), this.clock, cancellationToken).ConfigureAwait(false);
            }

            return await ArchiveFileOpener.OpenAsync(file.FilePath, dayFileFormat, this.maxSliceDecodesPerRead, this.clock, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Finds the current version of a group-month, its full file and current delta, and the indexes of those that can be read, from memory for every file unchanged since it was read.
        /// An older delta generation is never read.
        /// </summary>
        /// <returns>The version, or <c>null</c> when there is none or its full file cannot be read</returns>
        /// <exception cref="FileNotFoundException">A file of the version was retired while it was being read</exception>
        private async Task<IndexedVersion> FindVersionAsync<TSource, TRecord>(
            DayFileFormat<TSource, TRecord> dayFileFormat,
            CacheMonthFolder folder,
            string prefix,
            CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            ObjectDisposedException.ThrowIf(this.disposed, this);
            ArchiveVersion version = ArchiveFileName.FindCurrentVersion(folder.ArchiveFiles, prefix);
            if(version == null)
            {
                return null;
            }

            string key = Path.Combine(folder.DirectoryPath, prefix);
            this.versionsByPrefix.TryGetValue(key, out IndexedVersion cached);
            List<IndexedArchiveFile> files = new();
            bool unchanged = cached != null && cached.Files.Count == version.Paths.Count;
            foreach(string path in version.Paths)
            {
                FileStamp stamp = GetStamp(path);
                IndexedArchiveFile file = cached?.Files.FirstOrDefault(indexed => string.Equals(indexed.FilePath, path, StringComparison.Ordinal) && indexed.Stamp == stamp);
                if(file == null)
                {
                    unchanged = false;
                    file = await this.TryReadIndexAsync(dayFileFormat, folder.DirectoryPath, prefix, path, stamp, cancellationToken).ConfigureAwait(false);
                }

                if(file != null)
                {
                    files.Add(file);
                }
                else if(string.Equals(path, version.FullFilePath, StringComparison.Ordinal))
                {
                    // a delta only adds to its full file, so without the full file the group-month is not cached
                    return null;
                }
            }

            // any other set of files replaces the cached one: a new delta generation or full file, an older version restored, or one copied over a file
            IndexedVersion indexedVersion = unchanged ? cached : new IndexedVersion(files);
            indexedVersion.LastUseSequence = Interlocked.Increment(ref this.useSequence);
            if(!unchanged)
            {
                foreach(string replacedPath in this.Store(key, indexedVersion))
                {
                    await this.openFiles.DropAsync(replacedPath).ConfigureAwait(false);
                }
            }

            return indexedVersion;
        }

        /// <summary>
        /// Opens a file and reads its index, and has the open file kept for the reads to come
        /// </summary>
        /// <returns>The file's indexes, or <c>null</c> for a file that cannot be read, or was found so a moment ago and is unchanged since</returns>
        /// <exception cref="FileNotFoundException">The file was retired while it was being read</exception>
        private async Task<IndexedArchiveFile> TryReadIndexAsync<TSource, TRecord>(
            DayFileFormat<TSource, TRecord> dayFileFormat,
            string directory,
            string prefix,
            string path,
            FileStamp stamp,
            CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            if(this.unreadableFiles.TryGetValue(path, out UnreadableFile unreadable)
                && unreadable.Stamp == stamp
                && this.clock.GetUtcNow().UtcDateTime - unreadable.FoundUtc < UnreadableRecheckInterval)
            {
                return null;
            }

            try
            {
                Interlocked.Increment(ref this.totalFilesOpened);
                Interlocked.Increment(ref this.totalIndexesRead);
                return ArchiveFileName.TryGetFormat(path, out ArchiveFormat archiveFormat) && archiveFormat == ArchiveFormat.DbnPack
                    ? await this.ReadDbnPackIndexAsync(dayFileFormat, path, stamp, cancellationToken).ConfigureAwait(false)
                    : await this.ReadParquetIndexAsync(dayFileFormat, path, stamp, cancellationToken).ConfigureAwait(false);
            }
            catch(Exception ex) when(IsUnreadable(ex))
            {
                await this.MarkUnreadableAsync(directory, prefix, path, stamp, ex).ConfigureAwait(false);
                return null;
            }
        }

        /// <summary>
        /// Opens a DbnPack file and reads its index, keeping the index apart and the handle open for the reads to come
        /// </summary>
        /// <exception cref="FileNotFoundException">The file was retired before it was opened</exception>
        private async Task<IndexedArchiveFile> ReadDbnPackIndexAsync<TSource, TRecord>(DayFileFormat<TSource, TRecord> dayFileFormat, string path, FileStamp stamp, CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            SafeFileHandle handle = await HeldFileRetry.RunAsync(() => Task.FromResult(DbnPackReader.OpenHandle(path)), this.clock, cancellationToken).ConfigureAwait(false);
            DbnPackIndex dbnPackIndex;
            ArchiveIndex index;
            try
            {
                dbnPackIndex = await DbnPackReader.ReadIndexAsync(handle, path, cancellationToken).ConfigureAwait(false);
                index = DbnPackArchiveReader<TSource, TRecord>.CreateArchiveIndex(path, dbnPackIndex, dayFileFormat);
            }
            catch
            {
                handle.Dispose();
                throw;
            }

            await this.openFiles.HoldAsync(path, DbnPackFileHandle.Hold(handle)).ConfigureAwait(false);
            return new IndexedArchiveFile(path, stamp, index, dbnPackIndex, DbnPackArchiveReader<TSource, TRecord>.EstimateMemoryBytes(dbnPackIndex, index));
        }

        /// <summary>
        /// Opens a Parquet file, whose index is read with it, keeping the reader open for the reads to come: Parquet.Net reads a file's footer only as it opens it,
        /// so the footer stays with the open reader
        /// </summary>
        /// <exception cref="FileNotFoundException">The file was retired before it was opened</exception>
        private async Task<IndexedArchiveFile> ReadParquetIndexAsync<TSource, TRecord>(DayFileFormat<TSource, TRecord> dayFileFormat, string path, FileStamp stamp, CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            IArchiveFileReader<TRecord> reader = await ArchiveFileOpener.OpenAsync(path, dayFileFormat, this.maxSliceDecodesPerRead, this.clock, cancellationToken).ConfigureAwait(false);
            await this.openFiles.HoldAsync(path, reader).ConfigureAwait(false);
            return new IndexedArchiveFile(path, stamp, reader.Index, null, (long)reader.Index.Entries.Count * ArchiveFile.BytesPerIndexedDay);
        }

        /// <summary>
        /// Keeps a version in place of the one kept for its prefix, and drops the least recently used while the versions kept take more than the memory budget, though never the one stored,
        /// which the read storing it is about to use. Dropping a version's indexes closes none of its files.
        /// </summary>
        /// <returns>The paths of the replaced version's files that the new one does not have, whose open files to let go of</returns>
        private List<string> Store(string key, IndexedVersion version)
        {
            List<string> replacedPaths = new();
            lock(this.versionsLock)
            {
                if(this.disposed)
                {
                    return replacedPaths;
                }

                if(this.versionsByPrefix.TryGetValue(key, out IndexedVersion replaced))
                {
                    replacedPaths.AddRange(replaced.Files.Select(file => file.FilePath).Except(version.Files.Select(file => file.FilePath), StringComparer.Ordinal));
                }

                this.versionsByPrefix[key] = version;
                long heldMemoryBytes = this.versionsByPrefix.Values.Sum(entry => entry.EstimatedMemoryBytes);
                while(heldMemoryBytes > this.memoryBudgetBytes && this.versionsByPrefix.Count > 1)
                {
                    // the version just stored is left out by its key: reads of other versions in the meantime may have used them since
                    KeyValuePair<string, IndexedVersion> oldest = this.versionsByPrefix.Where(entry => !string.Equals(entry.Key, key, StringComparison.Ordinal))
                        .MinBy(entry => entry.Value.LastUseSequence);
                    this.versionsByPrefix.TryRemove(oldest);
                    heldMemoryBytes -= oldest.Value.EstimatedMemoryBytes;
                }
            }

            return replacedPaths;
        }

        /// <summary>
        /// Forgets the version kept for a prefix when it holds the file, lets go of the file, and remembers it as unreadable, reporting it once a day per file as it stood when it failed
        /// </summary>
        private async ValueTask MarkUnreadableAsync(string directory, string prefix, string path, FileStamp stamp, Exception ex)
        {
            string key = Path.Combine(directory, prefix);
            lock(this.versionsLock)
            {
                if(this.versionsByPrefix.TryGetValue(key, out IndexedVersion cached) && cached.Files.Any(file => string.Equals(file.FilePath, path, StringComparison.Ordinal)))
                {
                    this.versionsByPrefix.TryRemove(key, out _);
                }
            }

            await this.openFiles.DropAsync(path).ConfigureAwait(false);

            // set atomically, so two reads failing on the same file at once report it once between them
            DateTime now = this.clock.GetUtcNow().UtcDateTime;
            UnreadableFile marked = new(stamp, now.Date, now);
            while(true)
            {
                if(this.unreadableFiles.TryGetValue(path, out UnreadableFile existing))
                {
                    if(this.unreadableFiles.TryUpdate(path, marked, existing))
                    {
                        if(existing.Stamp == stamp && existing.ReportedOn == now.Date)
                        {
                            return;
                        }

                        break;
                    }
                }
                else if(this.unreadableFiles.TryAdd(path, marked))
                {
                    break;
                }
            }

            this.reportUnreadable(path, ex);
        }

        /// <summary>
        /// A file's size and last write time
        /// </summary>
        private readonly record struct FileStamp(long Length, DateTime LastWriteUtc);

        /// <summary>
        /// An unreadable file as it was found, the UTC day it was reported on, and when it was last found unreadable
        /// </summary>
        private readonly record struct UnreadableFile(FileStamp Stamp, DateTime ReportedOn, DateTime FoundUtc);

        /// <summary>
        /// An archive file's path and stamp, and its indexes as read when it was opened; the file itself is kept open apart, in <see cref="OpenArchiveFiles"/>
        /// </summary>
        private sealed class IndexedArchiveFile
        {
            public IndexedArchiveFile(string path, FileStamp stamp, ArchiveIndex index, DbnPackIndex dbnPackIndex, long estimatedMemoryBytes)
            {
                this.FilePath = path;
                this.Stamp = stamp;
                this.Index = index;
                this.DbnPackIndex = dbnPackIndex;
                this.EstimatedMemoryBytes = estimatedMemoryBytes;
            }

            public string FilePath { get; }

            public FileStamp Stamp { get; }

            /// <summary>
            /// Gets the cache's index of the file: every symbol-day it holds, with its record count.
            /// </summary>
            public ArchiveIndex Index { get; }

            /// <summary>
            /// Gets where each block of a DbnPack file sits, or <c>null</c> for a Parquet file, whose footer stays with its open reader.
            /// </summary>
            public DbnPackIndex DbnPackIndex { get; }

            /// <summary>
            /// Gets about how many bytes of heap the indexes keep.
            /// </summary>
            public long EstimatedMemoryBytes { get; }
        }

        /// <summary>
        /// The readable files of a version, its full file and then its current delta, and when the version was last used
        /// </summary>
        private sealed class IndexedVersion
        {
            public IndexedVersion(IReadOnlyList<IndexedArchiveFile> files)
            {
                this.Files = files;
                this.EstimatedMemoryBytes = files.Sum(file => file.EstimatedMemoryBytes);
            }

            /// <summary>
            /// Gets the readable files, the full file first, then its current delta.
            /// </summary>
            public IReadOnlyList<IndexedArchiveFile> Files { get; }

            /// <summary>
            /// Gets about how many bytes of heap the version's indexes keep.
            /// </summary>
            public long EstimatedMemoryBytes { get; }

            /// <summary>
            /// Gets or sets the catalog's use sequence number at the version's last use, larger meaning more recent.
            /// </summary>
            public long LastUseSequence { get; set; }

            /// <summary>
            /// Finds the file a symbol-day is read from: the delta when it lists the day, else the full file
            /// </summary>
            /// <returns>The file, or <c>null</c> when none lists the day</returns>
            public IndexedArchiveFile Locate(string symbol, int day, out ArchiveDayLocation location)
            {
                for(int i = this.Files.Count - 1; i >= 0; --i)
                {
                    if(this.Files[i].Index.TryLocate(symbol, day, out location))
                    {
                        return this.Files[i];
                    }
                }

                location = default;
                return null;
            }
        }
    }
}
