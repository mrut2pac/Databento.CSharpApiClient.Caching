using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Cache;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// The compaction, backup, restore and unpack steps, each through the package's public API with its defaults except where the settings say
    /// </summary>
    internal static class MaintenanceSteps
    {
        /// <summary>
        /// Compacts the cache in the mode given, its result saved under the step's name: <c>compact</c> in <see cref="CompactionMode.Auto"/>, <c>rebuild</c> in <see cref="CompactionMode.Rebuild"/>,
        /// which rewrites every group-month
        /// </summary>
        public static async Task CompactAsync(BenchmarkSettings settings, string step, CompactionMode mode, CancellationToken cancellationToken)
        {
            Console.WriteLine(Invariant($"Compacting {settings.CacheRoot} in {mode} mode with MaxParallelGroups {settings.MaxParallelGroups}"));
            long bytesBefore = FolderBytes(settings.CacheRoot);
            using ResourceSampler sampler = new();
            // the compactor paces by the bytes it reads, so a conversion or a rebuild with no day files shows its progress too
            using ProgressWatch<ArchiveCompactionProgress> progress = new(seen => ProgressLine.Report(step, seen.PercentDone, seen.EstimatedRemaining,
                Invariant($"group {seen.GroupNumber:N0} of {seen.PlannedGroups:N0}, {seen.DayFilesDone:N0} of {seen.PlannedDayFiles:N0} day files,")
                    + Invariant($" {seen.BytesDone / 1e9:N2} of {seen.PlannedBytes / 1e9:N2} GB"), sampler));
            DatabentoArchiveCompactor compactor = new(new ArchiveCompactorOptions
            {
                CacheRoot = settings.CacheRoot,
                ArchiveFormat = settings.ArchiveFormat,
                CompactionMode = mode,
                MaxParallelGroups = settings.MaxParallelGroups,
                Progress = progress,
            });
            ArchiveCompactionReport report = await compactor.CompactAsync(cancellationToken).ConfigureAwait(false);

            ResourceUse use = sampler.Stop();
            StepResult result = new() { Name = step, Resources = use };
            result.Values["GroupsCompacted"] = report.GroupsCompacted;
            result.Values["DeltasFolded"] = report.DeltasFolded;
            result.Values["FullFilesWritten"] = report.FullFilesWritten;
            result.Values["DayFilesAbsorbed"] = report.DayFilesAbsorbed;
            result.Values["SymbolDaysWritten"] = report.SymbolDaysWritten;
            result.Values["RowsWritten"] = report.RowsWritten;
            result.Values["BytesBefore"] = bytesBefore;
            result.Values["BytesAfter"] = FolderBytes(settings.CacheRoot);
            result.Values["FailedGroups"] = report.FailedGroups.Count;

            // as the cache records it: with no ArchiveFormat set, the compactor keeps the one an imported cache came with
            result.Values["ArchiveFormat"] = (int)CacheMetadata.Read(settings.CacheRoot, markLegacyAsCurrent: false).ArchiveFormat;
            result.Values["DayFilesPerSecond"] = report.DayFilesAbsorbed / Math.Max(0.001, use.ElapsedSeconds);
            result.Values["RowsPerSecond"] = report.RowsWritten / Math.Max(0.001, use.ElapsedSeconds);
            result.Save(settings.ResultsFolder);
            Console.WriteLine(Invariant($"Compaction done: {report.GroupsCompacted:N0} group-months, {report.DayFilesAbsorbed:N0} day files into {report.FullFilesWritten:N0} archive files,")
                + Invariant($" {report.RowsWritten:N0} rows, {bytesBefore / 1e9:N2} GB to {result.Values["BytesAfter"] / 1e9:N2} GB in {use.ElapsedSeconds:N0} s, peak {use.PeakWorkingSetMB:N0} MB ")
                + Invariant($"working set, {use.PeakPrivateMemoryMB:N0} MB committed, {use.AverageCoresBusy:N1} cores, GC paused {use.GcPausePercent:N1}%"));
            if(report.FailedGroups.Count > 0)
            {
                throw new InvalidDataException(Invariant($"{report.FailedGroups.Count} groups failed to compact; the first: {report.FailedGroups[0]}"));
            }
        }

        public static async Task BackUpAsync(BenchmarkSettings settings, CancellationToken cancellationToken)
        {
            Console.WriteLine(Invariant($"Backing up {settings.CacheRoot} to {settings.BackupFolder}"));
            using ResourceSampler sampler = new();
            using ProgressWatch<CacheBackupProgress> progress = new(seen => ProgressLine.Report("backup", seen.PercentDone, seen.EstimatedRemaining,
                Invariant($"{seen.Phase}, {seen.BytesDone / 1e9:N2} of {seen.PlannedBytes / 1e9:N2} GB"), sampler));
            DatabentoCacheBackup backup = new(new CacheBackupOptions
            {
                CacheRoot = settings.CacheRoot,
                Store = new LocalDirectoryBackupStore(settings.BackupFolder),
                StagingFolder = settings.StagingFolder,
                Retention = BackupRetention.KeepLast(1),
                Progress = progress,
            });
            CacheBackupReport report = await backup.BackUpAsync(force: true, cancellationToken).ConfigureAwait(false);

            ResourceUse use = sampler.Stop();
            StepResult result = new() { Name = "backup", Resources = use };
            result.Values["Files"] = report.FileCount;
            result.Values["Bytes"] = report.TotalBytes;
            result.Values["BackupBytes"] = FolderBytes(settings.BackupFolder);
            result.Values["MBPerSecond"] = report.TotalBytes / 1024.0 / 1024.0 / Math.Max(0.001, use.ElapsedSeconds);
            result.Save(settings.ResultsFolder);
            File.WriteAllText(Path.Combine(settings.ResultsFolder, "backup-name.txt"), report.Name);
            Console.WriteLine(Invariant($"Backup {report.Name} done: {report.FileCount:N0} files, {report.TotalBytes / 1e9:N2} GB in {use.ElapsedSeconds:N0} s ")
                + Invariant($"({result.Values["MBPerSecond"]:N0} MB/s), peak {use.PeakWorkingSetMB:N0} MB working set, {use.PeakPrivateMemoryMB:N0} MB committed"));
        }

        public static async Task RestoreAsync(BenchmarkSettings settings, CancellationToken cancellationToken)
        {
            string backupName = File.ReadAllText(Path.Combine(settings.ResultsFolder, "backup-name.txt")).Trim();
            if(Directory.Exists(settings.RestoredRoot) && Directory.EnumerateFileSystemEntries(settings.RestoredRoot).Any())
            {
                throw new IOException(Invariant($"{settings.RestoredRoot} is not empty: delete it before a restore, so the restore is timed into an empty folder."));
            }

            Console.WriteLine(Invariant($"Restoring {backupName} into {settings.RestoredRoot}"));
            using ResourceSampler sampler = new();
            using ProgressWatch<CacheRestoreProgress> progress = new(seen => ProgressLine.Report("restore", seen.PercentDone, seen.EstimatedRemaining,
                Invariant($"{seen.Phase}, {seen.BytesDone / 1e9:N2} of {(seen.PlannedBytes.HasValue ? Invariant($"{seen.PlannedBytes.Value / 1e9:N2}") : "?")} GB"), sampler));
            DatabentoCacheRestore restore = new(new CacheRestoreOptions
            {
                CacheRoot = settings.RestoredRoot,
                Store = new LocalDirectoryBackupStore(settings.BackupFolder),
                StagingFolder = settings.StagingFolder,
                InUseChecker = new NotInUseChecker(),
                Progress = progress,
            });
            CacheRestoreReport report = await restore.RestoreAsync(backupName, cancellationToken).ConfigureAwait(false);

            ResourceUse use = sampler.Stop();
            StepResult result = new() { Name = "restore", Resources = use };
            result.Values["Files"] = report.FileCount;
            result.Values["Bytes"] = report.TotalBytes;
            result.Values["MBPerSecond"] = report.TotalBytes / 1024.0 / 1024.0 / Math.Max(0.001, use.ElapsedSeconds);
            result.Save(settings.ResultsFolder);
            Console.WriteLine(Invariant($"Restore done: {report.FileCount:N0} files, {report.TotalBytes / 1e9:N2} GB in {use.ElapsedSeconds:N0} s ({result.Values["MBPerSecond"]:N0} MB/s), ")
                + Invariant($"peak {use.PeakWorkingSetMB:N0} MB working set, {use.PeakPrivateMemoryMB:N0} MB committed"));
        }

        /// <summary>
        /// Exports the cache to Parquet three times, each into a folder of its own under <see cref="BenchmarkSettings.ExportFolder"/>: the whole cache by month, the whole cache by day,
        /// and its first month alone by month
        /// </summary>
        /// <param name="settings">The settings of the run</param>
        /// <param name="firstMonth">The first day of the first month of the data</param>
        /// <param name="cancellationToken">Cancellation token</param>
        public static async Task ExportAsync(BenchmarkSettings settings, DateOnly firstMonth, CancellationToken cancellationToken)
        {
            await ExportOnceAsync(settings, "export-month", ExportPartitioning.Month, null, null, cancellationToken).ConfigureAwait(false);
            await ExportOnceAsync(settings, "export-day", ExportPartitioning.Day, null, null, cancellationToken).ConfigureAwait(false);
            await ExportOnceAsync(settings, "export-one-month", ExportPartitioning.Month, firstMonth, firstMonth.AddMonths(1).AddDays(-1), cancellationToken).ConfigureAwait(false);
        }

        private static async Task ExportOnceAsync(BenchmarkSettings settings, string name, ExportPartitioning partitioning, DateOnly? firstDay, DateOnly? lastDay, CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(settings.ExportFolder);
            string range = firstDay.HasValue ? Invariant($", {firstDay:yyyy-MM-dd} to {lastDay:yyyy-MM-dd}") : string.Empty;
            Console.WriteLine(Invariant($"Exporting {settings.CacheRoot} to {Path.Combine(settings.ExportFolder, name)} by {partitioning}{range}"));
            long cacheBytes = FolderBytes(settings.CacheRoot);
            using ResourceSampler sampler = new();
            using ProgressWatch<CacheExportProgress> progress = new(seen => ProgressLine.Report(name, seen.PercentDone, seen.EstimatedRemaining,
                Invariant($"group-month {seen.GroupMonthNumber:N0} of {seen.PlannedGroupMonths:N0}, {seen.BytesDone / 1e9:N2} of {seen.PlannedBytes / 1e9:N2} GB"), sampler));
            DatabentoCacheExport export = new(new CacheExportOptions
            {
                Progress = progress,
                CacheRoot = settings.CacheRoot,
                ParentDirectory = settings.ExportFolder,
                OutputDirectoryMode = OutputDirectoryMode.Fixed,
                Label = name,
                Partitioning = partitioning,
                FirstDay = firstDay,
                LastDay = lastDay,
            });
            CacheExportReport report = await export.ExportAsync(cancellationToken).ConfigureAwait(false);

            ResourceUse use = sampler.Stop();
            StepResult result = new() { Name = name, Resources = use };
            result.Values["FilesWritten"] = report.FilesWritten.Count;
            result.Values["FilesLeftOut"] = report.LeftOutFiles.Count;
            result.Values["SymbolDaysWritten"] = report.SymbolDaysWritten;
            result.Values["RowsWritten"] = report.RowsWritten;
            result.Values["BytesWritten"] = report.BytesWritten;
            result.Values["CacheBytes"] = cacheBytes;
            result.Values["RowsPerSecond"] = report.RowsWritten / Math.Max(0.001, use.ElapsedSeconds);
            result.Save(settings.ResultsFolder);
            Console.WriteLine(Invariant($"Export {name} done: {report.FilesWritten.Count:N0} files, {report.RowsWritten:N0} rows, {report.BytesWritten / 1e9:N2} GB from a {cacheBytes / 1e9:N2} GB ")
                + Invariant($"cache in {use.ElapsedSeconds:N0} s, {report.LeftOutFiles.Count:N0} left out, peak {use.PeakWorkingSetMB:N0} MB working set, {use.AverageCoresBusy:N1} cores"));
            if(report.LeftOutFiles.Count > 0)
            {
                throw new InvalidDataException(Invariant($"{report.LeftOutFiles.Count} files left out of {name}; the first: {report.LeftOutFiles[0].RelativePath}: {report.LeftOutFiles[0].Reason}"));
            }
        }

        /// <summary>
        /// Unpacks the restored cache's archive back into day files, so the queries after it read the day files unpacking wrote
        /// </summary>
        public static async Task UnpackAsync(BenchmarkSettings settings, CancellationToken cancellationToken)
        {
            Console.WriteLine(Invariant($"Unpacking {settings.RestoredRoot} with MaxParallelGroups {settings.MaxParallelGroups}"));
            long bytesBefore = FolderBytes(settings.RestoredRoot);
            using ResourceSampler sampler = new();
            using ProgressWatch<ArchiveUnpackProgress> progress = new(seen => ProgressLine.Report("unpack", seen.PercentDone, seen.EstimatedRemaining,
                Invariant($"group-month {seen.GroupNumber:N0} of {seen.PlannedGroups:N0}, {seen.BytesDone / 1e9:N2} of {seen.PlannedBytes / 1e9:N2} GB"), sampler));
            DatabentoArchiveUnpacker unpacker = new(new ArchiveUnpackerOptions
            {
                CacheRoot = settings.RestoredRoot,
                MaxParallelGroups = settings.MaxParallelGroups,
                Progress = progress,
            });
            ArchiveUnpackReport report = await unpacker.UnpackAsync(cancellationToken).ConfigureAwait(false);

            ResourceUse use = sampler.Stop();
            StepResult result = new() { Name = "unpack", Resources = use };
            result.Values["GroupsUnpacked"] = report.GroupsUnpacked;
            result.Values["DayFilesWritten"] = report.DayFilesWritten;
            result.Values["ArchiveFilesDeleted"] = report.ArchiveFilesDeleted;
            result.Values["BytesBefore"] = bytesBefore;
            result.Values["BytesAfter"] = FolderBytes(settings.RestoredRoot);
            result.Values["FailedGroups"] = report.FailedGroups.Count;
            result.Values["DayFilesPerSecond"] = report.DayFilesWritten / Math.Max(0.001, use.ElapsedSeconds);
            result.Save(settings.ResultsFolder);
            Console.WriteLine(Invariant($"Unpack done: {report.ArchiveFilesDeleted:N0} archive files into {report.DayFilesWritten:N0} day files, {bytesBefore / 1e9:N2} GB ")
                + Invariant($"to {result.Values["BytesAfter"] / 1e9:N2} GB in {use.ElapsedSeconds:N0} s, peak {use.PeakWorkingSetMB:N0} MB working set, {use.PeakPrivateMemoryMB:N0} MB committed,")
                + Invariant($" {use.AverageCoresBusy:N1} cores"));
            if(report.FailedGroups.Count > 0)
            {
                throw new InvalidDataException(Invariant($"{report.FailedGroups.Count} groups failed to unpack; the ")
                    + Invariant($"first: {report.FailedGroups[0].GroupDisplayName}: {report.FailedGroups[0].Exception.Message}"));
            }
        }

        private static long FolderBytes(string folder)
        {
            return Directory.Exists(folder) ? new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length) : 0;
        }

        /// <summary>
        /// Nothing else uses the benchmark's restored cache
        /// </summary>
        private sealed class NotInUseChecker : ICacheInUseChecker
        {
            public bool IsInUse()
            {
                return false;
            }
        }
    }
}
