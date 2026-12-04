using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.Caching.Logging;
using Databento.CSharpApiClient.DataModel;

using Microsoft.Extensions.Logging;

namespace Databento.CSharpApiClient.Caching.Client
{
    /// <summary>
    /// Reads symbol-days from the cache, the day file first and then the archive, and saves downloaded ones as day files. A day file that
    /// cannot be parsed is deleted, so the day is downloaded again; the archive is only ever read.
    /// </summary>
    internal sealed class SymbolDayStore
    {
        private readonly string cacheRoot;

        private readonly ArchiveCatalog catalog;

        private readonly ILogger logger;

        /// <summary>
        /// Whether the root's <c>metadata.json</c> is known to be there, so it is written before the first day file
        /// </summary>
        private volatile bool metadataWritten;

        /// <summary>
        /// Each month folder's archive listing, kept across requests, by the folder's path; a folder no request looked at has none
        /// </summary>
        private readonly ConcurrentDictionary<string, MonthFolderListing> listings = new(StringComparer.Ordinal);

        /// <summary>
        /// Whether a day file that cannot be parsed is kept rather than deleted, as a reader of the cache writes nothing
        /// </summary>
        private readonly bool keepUnparseable;

        /// <summary>
        /// The clock the waits go by while another process holds a day file
        /// </summary>
        private readonly TimeProvider clock;

        private long monthFolderListingCount;

        /// <summary>
        /// Creates a store over a cache root
        /// </summary>
        /// <param name="cacheRoot">The cache root</param>
        /// <param name="cutoff">The day cutoff tag of the cache</param>
        /// <param name="catalog">The archive files, read when a day has no day file</param>
        /// <param name="logger">Told of each day served, saved or not cached</param>
        /// <param name="keepUnparseable">Whether a day file that cannot be parsed is kept rather than deleted, as a reader of the cache writes nothing</param>
        /// <param name="clock">Paces the tries of a day file another handle holds; <c>null</c> for the system's</param>
        public SymbolDayStore(string cacheRoot, string cutoff, ArchiveCatalog catalog, ILogger logger, bool keepUnparseable = false, TimeProvider clock = null)
        {
            this.cacheRoot = cacheRoot;
            this.clock = clock ?? TimeProvider.System;
            this.Cutoff = cutoff;
            this.catalog = catalog;
            this.logger = logger;
            this.keepUnparseable = keepUnparseable;
        }

        /// <summary>
        /// Gets the day cutoff tag of the cache.
        /// </summary>
        public string Cutoff { get; }

        /// <summary>
        /// Gets or sets what is called when a read finds no day file, before it goes to the archive, so a test can unpack the day just then.
        /// </summary>
        internal Action DayFileMissed { get; set; }

        /// <summary>
        /// Gets how many times a month folder was listed, for tests.
        /// </summary>
        internal long MonthFolderListingCount => Interlocked.Read(ref this.monthFolderListingCount);

        /// <summary>
        /// Gets a schema's month folder for one request: the first time it is asked for its archive files, it checks the folder's
        /// last-write time against the listing kept from earlier requests, and lists the folder again only when it may have changed
        /// </summary>
        public CacheMonthFolder GetMonthFolder(string dataset, string schema, DateTime day)
        {
            string directory = DayFileName.GetMonthDirectory(this.cacheRoot, dataset, schema, day.Year, day.Month);
            MonthFolderListing listing = this.listings.GetOrAdd(directory, static (path, store) => new MonthFolderListing(path, store.CountMonthFolderListing), this);
            return new CacheMonthFolder(dataset, schema, day.Year, day.Month, this.Cutoff, listing);
        }

        /// <summary>
        /// Reads a symbol-day: its day file in the day folder, else a legacy day file in the month folder, each opened by name, else the
        /// archive
        /// </summary>
        /// <param name="schema">Schema served</param>
        /// <param name="folder">Month folder of the day</param>
        /// <param name="symbol">Databento raw symbol</param>
        /// <param name="day">UTC day</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <param name="logServed">Whether where the day was served from, or that it is not cached, is logged; not for a look at what a
        /// bypass would replace</param>
        /// <param name="range">The time range wanted, or <c>null</c> for the whole day: an archive file kept in time slices then returns the
        /// records of the slices the range covers, every record of the range among them; a day file returns its whole day</param>
        /// <returns>The records, empty for a day cached as empty, or <c>null</c> when the day is not cached</returns>
        /// <exception cref="IOException">Its day file or an archive file is still held by another handle after the tries of
        /// <see cref="HeldFileRetry"/>, or reading the day's archive file failed on the disk twice: whether the day is cached is unknown, so
        /// it is not read as not cached</exception>
        public async Task<TSource[]> ReadAsync<TSource, TRecord>(
            CachedSchema<TSource, TRecord> schema,
            CacheMonthFolder folder,
            string symbol,
            DateTime day,
            CancellationToken cancellationToken,
            bool logServed = true,
            ArchiveTimeRange? range = null)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            TRecord[] dayFileRecords = await this.TryReadDayFilesAsync(schema.Format, folder, symbol, day, logServed, cancellationToken).ConfigureAwait(false);
            if(dayFileRecords != null)
            {
                return dayFileRecords;
            }

            this.DayFileMissed?.Invoke();
            TRecord[] records = await this.ReadArchiveAsync(schema.Format, folder, symbol, day, logServed, range, cancellationToken).ConfigureAwait(false);
            if(records == null && folder.DropListingIfChanged())
            {
                // a compaction since the listing may have absorbed the day file and deleted it, or an unpack written it and retired the archive
                records = await this.TryReadDayFilesAsync(schema.Format, folder, symbol, day, logServed, cancellationToken).ConfigureAwait(false)
                    ?? await this.ReadArchiveAsync(schema.Format, folder, symbol, day, logServed, range, cancellationToken).ConfigureAwait(false);
            }

            if(records == null && logServed)
            {
                this.logger.NotCached(symbol, day, folder.Schema, folder.Dataset);
            }

            return records;
        }

        /// <summary>
        /// Tells whether the cache holds a symbol-day, from its day file or legacy day file being there, readable or not, or the archive's
        /// index, reading no records
        /// </summary>
        /// <param name="schema">Schema served</param>
        /// <param name="folder">Month folder of the day</param>
        /// <param name="symbol">Databento raw symbol</param>
        /// <param name="day">UTC day</param>
        /// <param name="strict">Whether an archive file that cannot be read throws, rather than counting as not holding the day; one another
        /// handle still holds throws either way</param>
        /// <returns><c>true</c> when a day file or a readable archive file holds the day, empty or not</returns>
        public async Task<bool> ContainsAsync<TSource, TRecord>(CachedSchema<TSource, TRecord> schema, CacheMonthFolder folder, string symbol, DateTime day, bool strict = false)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            if(this.DayFilesExist(folder, symbol, day) || await this.ArchiveContainsAsync(schema.Format, folder, symbol, day, strict).ConfigureAwait(false))
            {
                return true;
            }

            // a compaction since the listing may have absorbed the day file and deleted it, or an unpack written it and retired the archive
            return folder.DropListingIfChanged()
                && (this.DayFilesExist(folder, symbol, day) || await this.ArchiveContainsAsync(schema.Format, folder, symbol, day, strict).ConfigureAwait(false));
        }

        /// <summary>
        /// Lists the folder, then reads a symbol-day from its archive: listed here, not inside the archive read, so a folder that cannot be listed fails the request
        /// rather than reading as not cached
        /// </summary>
        private async Task<TRecord[]> ReadArchiveAsync<TSource, TRecord>(
            DayFileFormat<TSource, TRecord> format,
            CacheMonthFolder folder,
            string symbol,
            DateTime day,
            bool logServed,
            ArchiveTimeRange? range,
            CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            _ = folder.ArchiveFiles;
            return await this.catalog.ReadSymbolDayAsync(format, folder, symbol, day, logServed, range, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Lists the folder, then tells whether its archive holds a symbol-day
        /// </summary>
        private async Task<bool> ArchiveContainsAsync<TSource, TRecord>(DayFileFormat<TSource, TRecord> format, CacheMonthFolder folder, string symbol, DateTime day, bool strict)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            _ = folder.ArchiveFiles;
            return await this.catalog.ContainsSymbolDayAsync(format, folder, symbol, day, strict).ConfigureAwait(false);
        }

        /// <summary>
        /// Tells whether a day file of a symbol-day exists under either of its names
        /// </summary>
        private bool DayFilesExist(CacheMonthFolder folder, string symbol, DateTime day)
        {
            return DayFileExists(DayFileName.GetPath(folder.DirectoryPath, symbol, day, this.Cutoff)) || DayFileExists(DayFileName.GetLegacyPath(folder.DirectoryPath, symbol, day, this.Cutoff));
        }

        /// <summary>
        /// Saves a symbol-day as a day file in its day folder, writing the root's metadata first when it has none. A legacy day file of the
        /// day counts as one already there: kept when not overwriting, and deleted once the new day file replaces it.
        /// </summary>
        /// <param name="format">The schema's day files</param>
        /// <param name="dataset">Databento dataset</param>
        /// <param name="symbol">Databento raw symbol</param>
        /// <param name="day">UTC day</param>
        /// <param name="records">The day's records; empty for a day saved as empty</param>
        /// <param name="overwrite">Whether a day file already there is replaced; when not, it is kept</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <param name="emptyReason">Why a day with no records is saved as empty, for the log; <c>null</c> for a day with records</param>
        /// <returns><c>true</c> when the day file now holds these records, <c>false</c> when one already there was kept or DBN cannot hold
        /// one of the records</returns>
        public async Task<bool> SaveAsync<TSource, TRecord>(
            DayFileFormat<TSource, TRecord> format,
            string dataset,
            string symbol,
            DateTime day,
            IReadOnlyList<TRecord> records,
            bool overwrite,
            CancellationToken cancellationToken,
            string emptyReason = null)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            if(!this.metadataWritten)
            {
                CacheMetadata.EnsureCreated(this.cacheRoot);
                this.metadataWritten = true;
            }

            string monthDirectory = DayFileName.GetMonthDirectory(this.cacheRoot, dataset, format.Schema, day.Year, day.Month);
            string legacyPath = DayFileName.GetLegacyPath(monthDirectory, symbol, day, this.Cutoff);
            if(!overwrite && DayFileExists(legacyPath))
            {
                this.logger.DayFileKept(Path.GetFileName(legacyPath), records.Count, symbol, day, format.Schema);
                return false;
            }

            string path = DayFileName.GetPath(monthDirectory, symbol, day, this.Cutoff);
            bool saved;
            try
            {
                saved = await DayFile.WriteAsync(path, format, dataset, symbol, day, records, overwrite, cancellationToken).ConfigureAwait(false);
            }
            catch(InvalidDataException ex)
            {
                // a value DBN refuses, such as an undefined side: the day is served as downloaded and asked for again next time
                this.logger.DayNotWritable(symbol, day, format.Schema, ex.Message);
                return false;
            }
            if(saved && overwrite)
            {
                // the new day file is read first, so a legacy one that stays is never served
                TryDelete(legacyPath, out _);
            }

            if(saved && records.Count == 0 && emptyReason != null)
            {
                this.logger.EmptyDaySaved(symbol, day, format.Schema, Path.GetFileName(path), emptyReason);
            }
            else if(saved)
            {
                this.logger.Saved(symbol, day, format.Schema, records.Count, Path.GetFileName(path));
            }
            else
            {
                this.logger.DayFileKept(Path.GetFileName(path), records.Count, symbol, day, format.Schema);
            }

            return saved;
        }

        /// <summary>
        /// Reads a symbol-day's day file, else its legacy day file
        /// </summary>
        /// <returns>The records, or <c>null</c> when neither is there and readable</returns>
        private async Task<TRecord[]> TryReadDayFilesAsync<TSource, TRecord>(
            DayFileFormat<TSource, TRecord> format,
            CacheMonthFolder folder,
            string symbol,
            DateTime day,
            bool logServed,
            CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            foreach(string path in new[] { DayFileName.GetPath(folder.DirectoryPath, symbol, day, this.Cutoff), DayFileName.GetLegacyPath(folder.DirectoryPath, symbol, day, this.Cutoff) })
            {
                TRecord[] records = await this.TryReadDayFileAsync(format, path, cancellationToken).ConfigureAwait(false);
                if(records != null)
                {
                    if(logServed)
                    {
                        this.logger.ServedFromDayFile(symbol, day, folder.Schema, Path.GetFileName(path), records.Length);
                    }

                    return records;
                }
            }

            return null;
        }

        /// <summary>
        /// Reads a day file opened by name; one that cannot be parsed is deleted, so the day is downloaded again, unless the store keeps it
        /// </summary>
        /// <returns>The records, or <c>null</c> when the file is not there, cannot be parsed or cannot be read</returns>
        /// <exception cref="IOException">Another process still holds the file after the last try</exception>
        private async Task<TRecord[]> TryReadDayFileAsync<TSource, TRecord>(DayFileFormat<TSource, TRecord> format, string path, CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            try
            {
                return await DayFile.ReadAsync(path, format, cancellationToken, this.clock).ConfigureAwait(false);
            }
            catch(Exception ex) when(ex is FileNotFoundException || ex is DirectoryNotFoundException)
            {
                // no day file, or compacted away since
            }
            catch(InvalidDataException ex) when(ex.InnerException is OverflowException)
            {
                // a legacy file of a value the record interface cannot give: whole, only not convertible, so kept as the compactor keeps it
                this.logger.DayFileNotRead(path, ex.Message);
            }
            catch(Exception ex) when((ex is InvalidDataException || ex is JsonException) && this.keepUnparseable)
            {
                // the owner deletes it and downloads the day again
                this.logger.DayFileNotRead(path, ex.Message);
            }
            catch(Exception ex) when(ex is InvalidDataException || ex is JsonException)
            {
                if(TryDelete(path, out string deleteError))
                {
                    this.logger.DayFileDeleted(path, ex.Message);
                }
                else
                {
                    this.logger.DayFileNotDeleted(path, ex.Message, deleteError);
                }
            }
            catch(Exception ex) when((ex is IOException && !HeldFileRetry.IsSharingViolation(ex)) || ex is UnauthorizedAccessException)
            {
                // the disk's, not the file's: left as it is. A file another process still holds is thrown rather than taken for missing, which
                // would download the day again
                this.logger.DayFileNotRead(path, ex.Message);
            }

            return null;
        }

        private void CountMonthFolderListing()
        {
            Interlocked.Increment(ref this.monthFolderListingCount);
        }

        /// <summary>
        /// Tells whether a day file is there; unlike <see cref="File.Exists(string)"/>, which answers false for any I/O failure, a failure
        /// other than the file or its folder not being there throws
        /// </summary>
        private static bool DayFileExists(string path)
        {
            try
            {
                File.GetAttributes(path);
                return true;
            }
            catch(Exception ex) when(ex is FileNotFoundException || ex is DirectoryNotFoundException)
            {
                return false;
            }
        }

        /// <summary>
        /// Deletes a day file that cannot be parsed
        /// </summary>
        /// <returns><c>false</c> when it could not be deleted, with why: it is read again next time, and deleted then</returns>
        private static bool TryDelete(string path, out string error)
        {
            try
            {
                File.Delete(path);
                error = null;
                return true;
            }
            catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException)
            {
                error = ex.Message;
                return false;
            }
        }
    }
}
