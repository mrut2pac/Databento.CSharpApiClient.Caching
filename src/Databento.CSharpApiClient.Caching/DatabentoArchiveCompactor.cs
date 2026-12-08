using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Archive.DbnPack;
using Databento.CSharpApiClient.Caching.Backup;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.Caching.Common;
using Databento.CSharpApiClient.Caching.Compaction;
using Databento.CSharpApiClient.Caching.Logging;
using Databento.CSharpApiClient.Caching.Progress;

using Microsoft.Extensions.Logging;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// Folds a cache's day files into Parquet archive files, one per dataset, schema, group and UTC month: a full file and at most one delta, by <see cref="ArchiveCompactorOptions.CompactionMode"/>.
    /// Each new file is checked by <see cref="ArchiveCompactorOptions.Verification"/> before it is published, and only then are the files it replaces and its day files deleted,
    /// so a reader always finds either the previous version or the new one. A group that fails is reported and left as it was while the run goes on. A run holds the cache root's lock,
    /// so a second compaction, backup or restore of the root is refused while it goes on.
    /// </summary>
    public sealed class DatabentoArchiveCompactor
    {
        private readonly ArchiveCompactorOptions options;

        /// <summary>
        /// Creates a compactor
        /// </summary>
        /// <param name="options">Run settings, copied: a later change to them does not reach the compactor</param>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is <c>null</c></exception>
        /// <exception cref="ArgumentException">The cache root is not given, a setting is out of range, or a dry run's folder is not given, holds the cache root or is inside it</exception>
        public DatabentoArchiveCompactor(ArchiveCompactorOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);

            this.options = Copy(options);
            ArgumentException.ThrowIfNullOrEmpty(this.options.CacheRoot, nameof(options));
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(this.options.MaxParallelGroups, nameof(options));
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(this.options.MaxDeltaGeneration, nameof(options));
            ArgumentOutOfRangeException.ThrowIfNegative(this.options.MaxDeltaSizePercent, nameof(options));
            ArgumentOutOfRangeException.ThrowIfNegative(this.options.MinDayAgeDays, nameof(options));
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(this.options.RetireAttempts, nameof(options));
            ArgumentOutOfRangeException.ThrowIfLessThan(this.options.RetireRetryDelay, TimeSpan.Zero, nameof(options));
            if(this.options.DbnBlockCompressionLevel < DbnBlock.MinCompressionLevel || this.options.DbnBlockCompressionLevel > DbnBlock.MaxCompressionLevel)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options),
                    this.options.DbnBlockCompressionLevel,
                    Invariant($"DbnBlockCompressionLevel is a zstd level from {DbnBlock.MinCompressionLevel} to {DbnBlock.MaxCompressionLevel}."));
            }

            if(this.options.Clock == null || this.options.DayChecks == null || this.options.DayChecks.Any(check => check == null))
            {
                throw new ArgumentException("Clock and DayChecks are required, and DayChecks holds no null check.", nameof(options));
            }

            if(!Enum.IsDefined(this.options.CompactionMode) || !Enum.IsDefined(this.options.EmptyDayArchiving) || !Enum.IsDefined(this.options.Verification)
                || (this.options.ArchiveFormat.HasValue && !Enum.IsDefined(this.options.ArchiveFormat.Value)) || !Enum.IsDefined(this.options.DbnBlockOrder)
                || (this.options.DbnBlockEncoding.HasValue && !Enum.IsDefined(this.options.DbnBlockEncoding.Value)))
            {
                throw new ArgumentException(
                    "CompactionMode, EmptyDayArchiving, Verification, ArchiveFormat, DbnBlockOrder and DbnBlockEncoding take one of their enum's values.",
                    nameof(options));
            }

            if(this.options.DbnBlockEncodingBySchema == null
                || this.options.DbnBlockEncodingBySchema.Any(pair => !DbnPackArchive.HasWordTransforms(pair.Key) || !Enum.IsDefined(pair.Value)))
            {
                throw new ArgumentException(
                    "DbnBlockEncodingBySchema is required, and maps the names of schemas the cache holds, such as statistics, to DbnBlockEncodingChoice values.",
                    nameof(options));
            }

            if(this.options.DryRun)
            {
                CacheFolders.ThrowIfDryRunFolderInvalid(this.options.DryRunFolder, this.options.CacheRoot);
            }
        }

        /// <summary>
        /// Gets or sets what is called with each temporary file's path once it is written, before it is verified, so a test can tamper with it.
        /// </summary>
        internal Action<string> OnTemporaryFileWritten { get; set; }

        /// <summary>
        /// Gets or sets what deletes each file the run retires, <see cref="File.Delete"/> when <c>null</c>, so a test can fail a delete on any platform.
        /// </summary>
        internal Action<string> DeleteFile { get; set; }

        /// <summary>
        /// Runs the compaction over the whole cache, holding the root's lock file <c>cache.lock</c> while it does. An existing root with nothing in it has nothing to compact.
        /// A canceled run returns what it did until then, with <see cref="ArchiveCompactionReport.Canceled"/> set.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token; checked between groups and symbol-days, in every group in flight</param>
        /// <returns>What the run did</returns>
        /// <exception cref="DirectoryNotFoundException">The cache root does not exist</exception>
        /// <exception cref="InvalidOperationException">A restore of the cache is in progress, or was stopped before it finished; another compaction, backup, restore or unpack holds the root's lock;
        /// or the root holds files but no <c>metadata.json</c></exception>
        /// <exception cref="InvalidDataException">The root's <c>metadata.json</c> is not one this package accepts</exception>
        public async Task<ArchiveCompactionReport> CompactAsync(CancellationToken cancellationToken = default)
        {
            LoggedRefusal refusal = new(this.options.CacheRoot, "the compaction", reason => this.options.Logger.CompactionRefused(this.options.CacheRoot, reason));
            try
            {
                return await this.RunCompactionAsync(refusal, cancellationToken).ConfigureAwait(false);
            }
            catch(Exception ex) when(!refusal.IsNotedRefusal(ex) && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                this.options.Logger.CompactionFailed(this.options.CacheRoot, ex);
                throw;
            }
        }

        private static ArchiveCompactorOptions Copy(ArchiveCompactorOptions options)
        {
            return new ArchiveCompactorOptions
            {
                CacheRoot = options.CacheRoot,
                CompactionMode = options.CompactionMode,
                ArchiveFormat = options.ArchiveFormat,
                DbnBlockOrder = options.DbnBlockOrder,
                DbnBlockCompressionLevel = options.DbnBlockCompressionLevel,
                DbnBlockEncoding = options.DbnBlockEncoding,
                DbnBlockEncodingBySchema = options.DbnBlockEncodingBySchema?.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
                MaxDeltaGeneration = options.MaxDeltaGeneration,
                MaxDeltaSizePercent = options.MaxDeltaSizePercent,
                MinDayAgeDays = options.MinDayAgeDays,
                EmptyDayArchiving = options.EmptyDayArchiving,
                Verification = options.Verification,
                DayChecks = options.DayChecks?.ToArray(),
                DryRun = options.DryRun,
                DeleteEmptyDayDirectories = options.DeleteEmptyDayDirectories,
                DryRunFolder = options.DryRunFolder,
                RetireAttempts = options.RetireAttempts,
                RetireRetryDelay = options.RetireRetryDelay,
                MaxParallelGroups = options.MaxParallelGroups,
                Clock = options.Clock,
                Progress = options.Progress,
                Logger = NonThrowingLogger.Wrap(options.Logger),
            };
        }

        /// <summary>
        /// Runs the compaction, as <see cref="CompactAsync"/> says, logging each refusal where it is thrown
        /// </summary>
        /// <param name="refusal">Logs each refusal where it is thrown and notes it</param>
        /// <param name="cancellationToken">Cancellation token</param>
        private async Task<ArchiveCompactionReport> RunCompactionAsync(LoggedRefusal refusal, CancellationToken cancellationToken)
        {
            refusal.ThrowIfRestoring();
            if(!Directory.Exists(this.options.CacheRoot))
            {
                throw refusal.Refuse(new DirectoryNotFoundException(Invariant($"The cache root {this.options.CacheRoot} does not exist.")));
            }

            ArchiveCompactionReport report = new(this.options.DryRun);

            // only a dry run's folder this run creates is deleted after it: one that was there may hold other files
            bool createsDryRunFolder = this.options.DryRun && !Directory.Exists(this.options.DryRunFolder);
            CacheMetadata metadata = CacheMetadata.Read(this.options.CacheRoot);
            if(metadata == null)
            {
                // a lock file a killed run left, which only Linux leaves behind, is no file of a cache
                if(Directory.EnumerateFileSystemEntries(this.options.CacheRoot).Any(entry => !CacheRootLock.IsLockFile(entry)))
                {
                    throw refusal.Refuse(new InvalidOperationException(Invariant($"{this.options.CacheRoot} holds files but no {CacheMetadata.FileName}, so it is no cache this package wrote.")));
                }

                return report;
            }

            using(refusal.TakeLock())
            {
                // a restore that started before the lock was taken
                refusal.ThrowIfRestoring();

                // recorded before any group is written, so a run stopped halfway is finished in the same format by the next, set or not, and an
                // older build refuses a cache once it may hold DBNPK02 files
                ArchiveFormat archiveFormat = this.options.ArchiveFormat ?? metadata.ArchiveFormat;
                if(metadata.MustRecord(archiveFormat) && !this.options.DryRun)
                {
                    bool isFormatChanged = archiveFormat != metadata.ArchiveFormat;
                    metadata = CacheMetadata.SetArchiveFormat(this.options.CacheRoot, archiveFormat);
                    if(isFormatChanged)
                    {
                        this.options.Logger.ArchiveFormatRecorded(this.options.CacheRoot, archiveFormat);
                    }
                }

                try
                {
                    await this.CompactAllGroupsAsync(metadata.DayCutoff, archiveFormat, report, cancellationToken).ConfigureAwait(false);
                }
                catch(OperationCanceledException) when(cancellationToken.IsCancellationRequested)
                {
                    report.RunCanceled();
                }
                catch when(this.options.DryRun)
                {
                    // a failed dry run's files are only part of a run, as a canceled one's are
                    this.DeleteDryRunFiles(report, createsDryRunFolder);
                    throw;
                }

                if(report.Canceled && this.options.DryRun)
                {
                    report.DryRunFolderLeft = this.DeleteDryRunFiles(report, createsDryRunFolder);
                }
            }

            if(report.Canceled)
            {
                this.options.Logger.CompactionCanceled(this.options.CacheRoot, report.GroupsCompacted);
            }
            else if(this.options.Logger.IsEnabled(LogLevel.Information))
            {
                this.options.Logger.CompactionFinished(
                    this.options.CacheRoot,
                    report.GroupsCompacted,
                    report.FailedGroups.Count,
                    report.DayFilesAbsorbed,
                    report.DayFilesDeleted,
                    report.FilesLeft.Count);
            }

            return report;
        }

        /// <summary>
        /// Deletes what a canceled or failed dry run wrote: its files, the folders under the dry run's folder they leave empty, and the dry run's folder when this run created it
        /// and it is left empty; what cannot be deleted is logged and returned
        /// </summary>
        private LeftFolder DeleteDryRunFiles(ArchiveCompactionReport report, bool createdByTheRun)
        {
            string dryRunFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(this.options.DryRunFolder));
            int filesLeft = 0;
            long bytesLeft = 0;
            foreach(string path in report.DryRunFilesWritten.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    File.Delete(path);
                }
                catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException)
                {
                    FileInfo file = new(path);
                    ++filesLeft;
                    bytesLeft += file.Exists ? file.Length : 0;
                    continue;
                }

                // not recursive: a folder goes only when empty, so an earlier run's files keep theirs
                for(string folder = Path.GetDirectoryName(Path.GetFullPath(path));
                    folder != null && folder.Length > dryRunFolder.Length && CacheFolders.IsInside(folder, dryRunFolder);
                    folder = Path.GetDirectoryName(folder))
                {
                    try
                    {
                        Directory.Delete(folder);
                    }
                    catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException)
                    {
                        break;
                    }
                }
            }

            LeftFolder left = filesLeft > 0
                ? new LeftFolder(dryRunFolder, filesLeft, bytesLeft)
                : BackupFolders.DeleteCreatedFolder(dryRunFolder, createdByTheRun);
            if(left != null)
            {
                this.options.Logger.DryRunFilesLeft(left.Path, left.FileCount, left.TotalBytes);
            }

            return left;
        }

        private static async Task CompactGroupAsync(GroupToCompact group, CompactionRun run, CancellationToken cancellationToken)
        {
            try
            {
                await group.Handler.CompactAsync(group.Request, run, cancellationToken).ConfigureAwait(false);
            }
            catch(Exception ex) when(ex is not OperationCanceledException)
            {
                run.Options.Logger.GroupFailed(group.Request.DisplayName, ex.Message, ex);
                run.Report.GroupFailed(group.Request.DisplayName, ex);
            }
        }

        /// <summary>
        /// Compacts every group of the cache, as many at once as <see cref="ArchiveCompactorOptions.MaxParallelGroups"/> allows
        /// </summary>
        /// <param name="cutoff">The cache's day cutoff tag</param>
        /// <param name="archiveFormat">The format the run writes archive files in</param>
        /// <param name="report">The run's report</param>
        /// <param name="cancellationToken">Cancellation token</param>
        private async Task CompactAllGroupsAsync(string cutoff, ArchiveFormat archiveFormat, ArchiveCompactionReport report, CancellationToken cancellationToken)
        {
            CompactionRun run = new(this.options, cutoff, archiveFormat, report, this.OnTemporaryFileWritten, this.DeleteFile);
            this.options.Logger.CompactionPlanning(this.options.CacheRoot);

            // a folder of no dataset or no archived schema is reported as skipped
            List<MonthFolder> monthFolders = MonthFolders.Enumerate(this.options.CacheRoot, _ => true, _ => true, report.FolderSkipped).ToList();
            CompactionProgress progressTracker = this.PlanRun(monthFolders, run);
            long startTimestamp = this.options.Clock.GetTimestamp();
            ParallelOptions parallelOptions = new()
            {
                MaxDegreeOfParallelism = this.options.MaxParallelGroups,
                CancellationToken = cancellationToken,
            };

            // the groups come one at a time from a lazy listing, so each month folder is listed right before its groups start
            await Parallel.ForEachAsync(this.EnumerateGroups(monthFolders, run), parallelOptions, async (group, groupCancellationToken) =>
            {
                long estimatedGroupBytes = CompactionWork.EstimateBytes(group.Request, run);
                ArchiveCompactionProgress started = progressTracker.StartGroup(
                    group.Request.RelativeDirectory,
                    group.Request.Group,
                    group.Request.DayFiles.Count,
                    this.options.Clock.GetElapsedTime(startTimestamp),
                    estimatedGroupBytes);
                ProgressMath.ReportIgnoringErrors(this.options.Progress, started);
                this.options.Logger.GroupStarted(group.Request.RelativeDirectory, group.Request.Group, group.Request.DayFiles.Count);
                await CompactGroupAsync(group, run, groupCancellationToken).ConfigureAwait(false);
                ArchiveCompactionProgress ended = progressTracker.EndGroup(
                    group.Request.RelativeDirectory,
                    group.Request.Group,
                    group.Request.DayFiles.Count,
                    estimatedGroupBytes,
                    started.GroupNumber,
                    this.options.Clock.GetElapsedTime(startTimestamp));
                ProgressMath.ReportIgnoringErrors(this.options.Progress, ended);
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Lists each month folder's groups as they are asked for, so a group's day files are snapshotted just before it is compacted
        /// </summary>
        private IEnumerable<GroupToCompact> EnumerateGroups(List<MonthFolder> monthFolders, CompactionRun run)
        {
            foreach(MonthFolder monthFolder in monthFolders)
            {
                foreach(ArchiveGroupRequest request in this.TryFindGroups(monthFolder, run))
                {
                    yield return new GroupToCompact(monthFolder.Handler, request);
                }
            }
        }

        /// <summary>
        /// Counts the groups and day files the run will compact, so its progress can be told. Only listed here; a month folder that cannot be listed is reported when it is compacted.
        /// </summary>
        private CompactionProgress PlanRun(List<MonthFolder> monthFolders, CompactionRun run)
        {
            ArchiveCompactionReport planningReport = new(this.options.DryRun);
            int groupCount = 0;
            long dayFileCount = 0;
            long estimatedBytes = 0;
            foreach(MonthFolder monthFolder in monthFolders)
            {
                try
                {
                    foreach(ArchiveGroupRequest request in this.FindGroups(monthFolder, run, planningReport))
                    {
                        ++groupCount;
                        dayFileCount += request.DayFiles.Count;
                        estimatedBytes += CompactionWork.EstimateBytes(request, run);
                    }
                }
                catch(Exception ex) when(ex is not OperationCanceledException)
                {
                    // reported when the folder is listed again to be compacted
                }
            }

            this.options.Logger.CompactionStarted(this.options.CacheRoot, this.options.CompactionMode, this.options.DryRun, groupCount, dayFileCount);
            return new CompactionProgress(groupCount, dayFileCount, estimatedBytes);
        }

        /// <summary>
        /// Lists a month folder's day files, those in its day folders, and groups them by the archive file they go into, adding the groups with no day files
        /// that still have work (<see cref="HasWorkWithoutDayFiles"/>). Each group keeps its archive and temporary files as listed, so its run lists nothing again.
        /// A file whose name is no day file of the cache's cutoff and of the folder's month and day, or that is not where the cache writes its kind, is left as it is,
        /// and so is a day file younger than <see cref="ArchiveCompactorOptions.MinDayAgeDays"/>.
        /// </summary>
        private List<ArchiveGroupRequest> FindGroups(MonthFolder monthFolder, CompactionRun run, ArchiveCompactionReport report)
        {
            string cutoff = run.Cutoff;
            int year = monthFolder.Month.Year;
            int month = monthFolder.Month.Month;
            string schema = monthFolder.Handler.Schema;
            DateTime newestEligibleDay = this.options.Clock.GetUtcNow().UtcDateTime.Date.AddDays(-this.options.MinDayAgeDays);
            MonthFolderFiles files = MonthFolderFiles.List(monthFolder.DirectoryPath, monthFolder.Dataset, schema, year, month, cutoff, date =>
            {
                if(this.options.MinDayAgeDays > 0 && date > newestEligibleDay)
                {
                    report.DayFileTooRecent();
                    return false;
                }

                return true;
            });

            // looking for work reads the archive files, so each group is looked at once
            List<string> groupsWithoutDayFiles = files.ArchiveFilesByGroup
                .Where(group => !files.DayFilesByGroup.ContainsKey(group.Key) && this.HasWorkWithoutDayFiles(monthFolder, group.Key, group.Value, cutoff, run.ArchiveFormat))
                .Select(group => group.Key)
                .ToList();
            string relativeDirectory = Path.GetRelativePath(this.options.CacheRoot, monthFolder.DirectoryPath);
            return files.DayFilesByGroup.Keys
                .Concat(groupsWithoutDayFiles)
                .OrderBy(group => group, StringComparer.Ordinal)
                .Select(group => new ArchiveGroupRequest(
                    monthFolder.DirectoryPath,
                    relativeDirectory,
                    monthFolder.Dataset,
                    schema,
                    group,
                    year,
                    month,
                    files.DayFilesByGroup.GetValueOrDefault(group) ?? Array.Empty<FoundDayFile>(),
                    files.ArchiveFilesByGroup.GetValueOrDefault(group) ?? Array.Empty<string>(),
                    cutoff))
                .ToList();
        }

        /// <summary>
        /// Gets whether a group with no day files is worth compacting: to convert its version to the run's archive format, in <see cref="CompactionMode.Rebuild"/> to rewrite its version,
        /// in <see cref="CompactionMode.Full"/> to fold its delta into a rebuild, and in a real run to clear what a killed run or a locked delete left
        /// (a temporary file, an older generation or version, an orphan delta)
        /// </summary>
        /// <param name="monthFolder">The group's month folder</param>
        /// <param name="group">The group</param>
        /// <param name="archiveFiles">The group's archive and temporary files, as the month folder's listing found them</param>
        /// <param name="cutoff">The cache's day cutoff tag</param>
        /// <param name="archiveFormat">The format the run writes archive files in</param>
        private bool HasWorkWithoutDayFiles(MonthFolder monthFolder, string group, IReadOnlyList<string> archiveFiles, string cutoff, ArchiveFormat archiveFormat)
        {
            string prefix = ArchiveFileName.GetSearchPrefix(monthFolder.Dataset, monthFolder.Handler.Schema, group, monthFolder.Month.Year, monthFolder.Month.Month, cutoff);
            ArchiveVersion version = ArchiveFileName.FindCurrentVersion(archiveFiles, prefix);
            if(version != null && (version.Format != archiveFormat || this.options.CompactionMode == CompactionMode.Rebuild))
            {
                return true;
            }

            if(this.options.CompactionMode == CompactionMode.Full && version?.DeltaPath != null)
            {
                return true;
            }

            return !this.options.DryRun
                && (ArchiveFileName.FindFiles(archiveFiles, prefix).Count > (version?.Paths.Count ?? 0)
                    || archiveFiles.Any(path => ArchiveFileName.IsTemporaryFileOf(Path.GetFileName(path), prefix)));
        }

        private List<ArchiveGroupRequest> TryFindGroups(MonthFolder monthFolder, CompactionRun run)
        {
            try
            {
                return this.FindGroups(monthFolder, run, run.Report);
            }
            catch(Exception ex) when(ex is not OperationCanceledException)
            {
                // a folder that cannot be listed fails alone, as a group does
                string relativeDirectory = Path.GetRelativePath(this.options.CacheRoot, monthFolder.DirectoryPath);
                this.options.Logger.GroupFailed(relativeDirectory, ex.Message, ex);
                run.Report.GroupFailed(relativeDirectory, ex);
                return new List<ArchiveGroupRequest>();
            }
        }

        /// <summary>
        /// A group of day files and the schema it is compacted by
        /// </summary>
        private readonly record struct GroupToCompact(IArchiveSchemaHandler Handler, ArchiveGroupRequest Request);
    }
}
