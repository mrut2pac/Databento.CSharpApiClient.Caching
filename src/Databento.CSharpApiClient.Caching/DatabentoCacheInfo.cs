using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.Caching.Common;
using Databento.CSharpApiClient.Caching.Progress;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// Reads what a cache holds and what state it is in: its metadata, its locks and any restore in progress, and for each dataset's schema its files, symbols and days,
    /// from file names and archive indexes, no record decoded. It takes no lock and changes nothing, so it runs beside the cached client and any compaction, backup or restore;
    /// a file or folder one of them adds or deletes meanwhile may be counted or not.
    /// </summary>
    public static class DatabentoCacheInfo
    {
        private const string BackupNameFormat = "yyyyMMdd'T'HHmmss";

        /// <summary>
        /// Reads a cache
        /// </summary>
        /// <param name="cacheRoot">The cache's root folder</param>
        /// <param name="backupStore">A store whose backups are listed, or <c>null</c> to list none</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>What the cache holds</returns>
        /// <exception cref="ArgumentException"><paramref name="cacheRoot"/> is <c>null</c> or empty</exception>
        /// <exception cref="DirectoryNotFoundException">The cache root does not exist</exception>
        public static Task<CacheInfoReport> ReadAsync(string cacheRoot, IBackupStore backupStore = null, CancellationToken cancellationToken = default)
        {
            return ReadAsync(cacheRoot, backupStore, null, cancellationToken);
        }

        /// <summary>
        /// Reads a cache, telling <paramref name="progress"/> as each month folder is read and each schema completes, so a caller can show the schemas as they are read
        /// </summary>
        /// <param name="cacheRoot">The cache's root folder</param>
        /// <param name="backupStore">A store whose backups are listed, or <c>null</c> to list none</param>
        /// <param name="progress">Called directly after each month folder, one folder after another, or <c>null</c>; a <see cref="Progress{T}"/> posts its reports elsewhere and may
        /// reorder them. A handler that throws loses its report and changes nothing.</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>What the cache holds</returns>
        /// <exception cref="ArgumentException"><paramref name="cacheRoot"/> is <c>null</c> or empty</exception>
        /// <exception cref="DirectoryNotFoundException">The cache root does not exist</exception>
        public static async Task<CacheInfoReport> ReadAsync(string cacheRoot, IBackupStore backupStore, IProgress<CacheInfoProgress> progress, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrEmpty(cacheRoot);
            if(!Directory.Exists(cacheRoot))
            {
                throw new DirectoryNotFoundException(Invariant($"The cache root {cacheRoot} does not exist."));
            }

            CacheInfoReport report = new(cacheRoot)
            {
                RestoreMarkerText = ReadRestoreMarker(cacheRoot),
                OwnerLockFileExists = File.Exists(Path.Combine(cacheRoot, CacheOwnerLock.FileName)),
                CacheLockFileExists = File.Exists(Path.Combine(cacheRoot, CacheRootLock.FileName)),
            };

            CacheMetadata metadata = null;
            try
            {
                metadata = CacheMetadata.Read(cacheRoot);
            }
            catch(InvalidDataException ex)
            {
                report.MetadataError = ex.Message;
            }

            if(metadata != null)
            {
                report.HasMetadata = true;
                report.FormatVersion = metadata.FormatVersion;
                report.DayCutoff = metadata.DayCutoff;
                report.ArchiveFormat = metadata.ArchiveFormat;
                report.Schemas = await ReadSchemasAsync(cacheRoot, metadata.DayCutoff, progress, cancellationToken).ConfigureAwait(false);
            }
            else if(report.MetadataError == null)
            {
                report.HasMetadata = false;
            }

            if(backupStore != null)
            {
                report.Backups = await ListBackupsAsync(backupStore, cancellationToken).ConfigureAwait(false);
            }

            return report;
        }

        private static string ReadRestoreMarker(string cacheRoot)
        {
            string markerPath = Path.Combine(cacheRoot, CacheRestoreMarker.FileName);
            try
            {
                return File.Exists(markerPath) ? File.ReadAllText(markerPath).Trim() : null;
            }
            catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException)
            {
                return ex.Message;
            }
        }

        private static async Task<IReadOnlyList<CacheSchemaInfo>> ReadSchemasAsync(string cacheRoot, string cutoff, IProgress<CacheInfoProgress> progress, CancellationToken cancellationToken)
        {
            // listed first, so progress can say how many folders there are and which one ends its schema
            long startTimestamp = Stopwatch.GetTimestamp();
            List<MonthFolder> folders = MonthFolders.Enumerate(cacheRoot, _ => true, _ => true).ToList();
            List<CacheSchemaInfo> schemas = new();
            SchemaTally current = null;
            for(int i = 0; i < folders.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                MonthFolder folder = folders[i];
                if(current == null || !IsSameSchema(current.Info, folder))
                {
                    current = new SchemaTally(new CacheSchemaInfo(folder.Dataset, folder.Handler.Schema));
                }

                try
                {
                    await current.AddMonthFolderAsync(cacheRoot, folder, cutoff, cancellationToken).ConfigureAwait(false);
                }
                catch(DirectoryNotFoundException)
                {
                    // deleted since the listing, as a restore clearing the root deletes folders; what it held before is counted or not
                }

                CacheSchemaInfo completed = null;
                if(i == folders.Count - 1 || !IsSameSchema(current.Info, folders[i + 1]))
                {
                    completed = current.Finish();
                    schemas.Add(completed);
                }

                ProgressMath.ReportIgnoringErrors(
                    progress,
                    new CacheInfoProgress(Path.GetRelativePath(cacheRoot, folder.DirectoryPath), i + 1, folders.Count, Stopwatch.GetElapsedTime(startTimestamp), completed));
            }

            return schemas;
        }

        private static bool IsSameSchema(CacheSchemaInfo info, MonthFolder folder)
        {
            return string.Equals(info.Dataset, folder.Dataset, StringComparison.Ordinal) && string.Equals(info.Schema, folder.Handler.Schema, StringComparison.Ordinal);
        }

        private static async Task<IReadOnlyList<CacheBackupInfo>> ListBackupsAsync(IBackupStore backupStore, CancellationToken cancellationToken)
        {
            List<CacheBackupInfo> backups = new();
            foreach(string backupName in await backupStore.ListAsync(cancellationToken).ConfigureAwait(false))
            {
                DateTime? startUtc = DateTime.TryParseExact(
                    backupName,
                    BackupNameFormat,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                    out DateTime parsed)
                    ? parsed
                    : null;
                long? bytes = null;
                int? partCount = null;
                try
                {
                    partCount = await backupStore.GetPartCountAsync(backupName, cancellationToken).ConfigureAwait(false);
                    bytes = 0;
                    for(int part = 1; part <= partCount && bytes.HasValue; ++part)
                    {
                        Stream tarStream = await backupStore.OpenReadAsync(backupName, part, cancellationToken).ConfigureAwait(false);
                        await using(tarStream.ConfigureAwait(false))
                        {
                            bytes = tarStream.CanSeek ? bytes + tarStream.Length : null;
                        }
                    }
                }
                catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException || ex is NotSupportedException)
                {
                    // listed without its size
                    bytes = null;
                }

                backups.Add(new CacheBackupInfo(backupName, startUtc, bytes)
                {
                    PartCount = partCount,
                });
            }

            return backups;
        }

        /// <summary>
        /// What the month folders of one dataset's schema add up to, as they are read
        /// </summary>
        private sealed class SchemaTally
        {
            private readonly HashSet<string> symbols = new(StringComparer.Ordinal);

            private readonly SortedSet<ArchiveFormat> archiveFormats = new();

            private readonly List<string> unreadableArchiveFiles = new();

            public SchemaTally(CacheSchemaInfo info)
            {
                this.Info = info;
            }

            public CacheSchemaInfo Info { get; }

            public async Task AddMonthFolderAsync(string cacheRoot, MonthFolder folder, string cutoff, CancellationToken cancellationToken)
            {
                // symbol-days never cross a month, so a month's set is enough to count each once
                HashSet<(string Symbol, int Day)> symbolDays = new();

                // versions before 1.7.0 wrote their JSON day files into the month folder
                this.Info.LegacyFileCount += Directory.EnumerateFiles(folder.DirectoryPath, "*" + DayFileName.LegacyJsonExtension).LongCount();
                foreach(string dayDirectory in Directory.EnumerateDirectories(folder.DirectoryPath))
                {
                    foreach(string path in EnumerateFilesIfThere(dayDirectory))
                    {
                        string fileName = Path.GetFileName(path);
                        if(fileName.EndsWith(DayFileName.LegacyJsonExtension, StringComparison.Ordinal))
                        {
                            this.Info.LegacyFileCount++;
                        }
                        else if(fileName.EndsWith(ArchiveFileName.TemporaryFileExtension, StringComparison.Ordinal))
                        {
                            this.Info.TemporaryFileCount++;
                        }
                        else if(DayFileName.IsDayFile(path) && DayFileName.TryParse(fileName, cutoff, out string symbol, out DateTime date))
                        {
                            this.Info.DayFileCount++;
                            this.Info.DayFileBytes += TryGetLength(path);
                            this.AddSymbolDay(symbolDays, symbol, date);
                        }
                    }
                }

                string[] archiveFilePaths = ArchiveFileName.ListArchiveFiles(folder.DirectoryPath);
                foreach(string archiveFilePath in archiveFilePaths)
                {
                    this.Info.ArchiveFileCount++;
                    this.Info.ArchiveFileBytes += TryGetLength(archiveFilePath);
                    if(ArchiveFileName.TryGetFormat(archiveFilePath, out ArchiveFormat archiveFormat))
                    {
                        this.archiveFormats.Add(archiveFormat);
                    }
                }

                this.Info.TemporaryFileCount += Directory.EnumerateFiles(folder.DirectoryPath, "*" + ArchiveFileName.TemporaryFileExtension).LongCount();
                foreach(string path in FindCurrentVersionPaths(archiveFilePaths, folder, cutoff))
                {
                    try
                    {
                        ArchiveIndex index = await folder.Handler.ReadArchiveIndexAsync(path, cancellationToken).ConfigureAwait(false);
                        foreach(ArchiveIndexEntry entry in index.Entries)
                        {
                            this.AddSymbolDay(symbolDays, entry.Symbol, new DateTime(folder.Month.Year, folder.Month.Month, entry.Day));
                        }
                    }
                    catch(FileNotFoundException)
                    {
                        // retired by a compaction since the listing: its days are in the version that replaced it
                    }
                    catch(Exception ex) when(ex is not OperationCanceledException)
                    {
                        this.unreadableArchiveFiles.Add(Invariant($"{Path.GetRelativePath(cacheRoot, path)}: {ex.Message}"));
                    }
                }

                this.Info.SymbolDayCount += symbolDays.Count;
            }

            public CacheSchemaInfo Finish()
            {
                this.Info.SymbolCount = this.symbols.Count;
                this.Info.ArchiveFormats = this.archiveFormats.ToArray();
                this.Info.UnreadableArchiveFiles = this.unreadableArchiveFiles.ToArray();
                return this.Info;
            }

            private static IEnumerable<string> FindCurrentVersionPaths(string[] archiveFilePaths, MonthFolder folder, string cutoff)
            {
                HashSet<string> groups = new(StringComparer.Ordinal);
                foreach(string archiveFilePath in archiveFilePaths)
                {
                    if(ArchiveFileName.TryParseGroup(Path.GetFileName(archiveFilePath), folder.Dataset, folder.Handler.Schema, folder.Month.Year, folder.Month.Month, cutoff, out string group))
                    {
                        groups.Add(group);
                    }
                }

                foreach(string group in groups.Order(StringComparer.Ordinal))
                {
                    string prefix = ArchiveFileName.GetSearchPrefix(folder.Dataset, folder.Handler.Schema, group, folder.Month.Year, folder.Month.Month, cutoff);
                    ArchiveVersion version = ArchiveFileName.FindCurrentVersion(archiveFilePaths, prefix);
                    if(version != null)
                    {
                        foreach(string path in version.Paths)
                        {
                            yield return path;
                        }
                    }
                }
            }

            /// <summary>
            /// Lists a day folder's files, none when a compaction deleted the folder since it was listed, as it deletes the day folders it empties
            /// </summary>
            private static string[] EnumerateFilesIfThere(string dayDirectory)
            {
                try
                {
                    return Directory.GetFiles(dayDirectory);
                }
                catch(DirectoryNotFoundException)
                {
                    return Array.Empty<string>();
                }
            }

            private static long TryGetLength(string path)
            {
                try
                {
                    return new FileInfo(path).Length;
                }
                catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException)
                {
                    // deleted since the listing
                    return 0;
                }
            }

            private void AddSymbolDay(HashSet<(string Symbol, int Day)> symbolDays, string symbol, DateTime date)
            {
                symbolDays.Add((symbol, date.Day));
                this.symbols.Add(symbol);
                DateOnly day = DateOnly.FromDateTime(date);
                if(!this.Info.FirstDay.HasValue || day < this.Info.FirstDay.Value)
                {
                    this.Info.FirstDay = day;
                }

                if(!this.Info.LastDay.HasValue || day > this.Info.LastDay.Value)
                {
                    this.Info.LastDay = day;
                }
            }
        }
    }
}
