using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Backup;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.Caching.Logging;
using Databento.CSharpApiClient.Caching.Progress;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// Restores a cache root from a backup in the store. The tar, or every part of a split backup, is unpacked into the staging folder and every file, each tar's SHA-256 and the backup's
    /// <c>metadata.json</c> checked there, a split backup's parts all of the one backup and none missing;
    /// only then is the cache cleared as <see cref="CacheRestoreOptions.ExistingFiles"/> says and the backup's files moved in: by default its archive and temporary files are deleted and its day files
    /// kept. Throughout, the root's lock keeps compactions and backups off and the marker <c>RESTORE_IN_PROGRESS</c> keeps new cached clients off. The restore holds <c>owner.lock</c> while it runs,
    /// so it does not start beside a running owner and no owner opens during it; a reader, which takes no lock, is what <see cref="CacheRestoreOptions.InUseChecker"/> is for.
    /// A dry run unpacks and checks the backup into its own folder instead.
    /// </summary>
    public sealed class DatabentoCacheRestore
    {
        private const string RestoreDirectorySuffix = ".restore";

        private readonly CacheRestoreOptions options;

        /// <summary>
        /// Creates a restore
        /// </summary>
        /// <param name="options">Restore settings, copied: a later change to them does not reach the restore</param>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is <c>null</c></exception>
        /// <exception cref="ArgumentException">A folder, the store or the clock is not given, the folders hold one another, or a dry run's folder is not given or overlaps another folder</exception>
        public DatabentoCacheRestore(CacheRestoreOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);

            this.options = new CacheRestoreOptions
            {
                CacheRoot = options.CacheRoot,
                Store = options.Store,
                StagingFolder = options.StagingFolder,
                InUseChecker = options.InUseChecker,
                ExistingFiles = options.ExistingFiles,
                DryRun = options.DryRun,
                DryRunFolder = options.DryRunFolder,
                Clock = options.Clock,
                Logger = NonThrowingLogger.Wrap(options.Logger),
                Progress = options.Progress,
            };

            ArgumentException.ThrowIfNullOrEmpty(this.options.CacheRoot, nameof(options));
            ArgumentException.ThrowIfNullOrEmpty(this.options.StagingFolder, nameof(options));
            if(this.options.Store == null || this.options.Clock == null)
            {
                throw new ArgumentException("Store and Clock are required.", nameof(options));
            }

            BackupFolders.ThrowIfOverlapping(nameof(options), this.options.Store, this.options.CacheRoot, this.options.StagingFolder);
            if(!Enum.IsDefined(this.options.ExistingFiles))
            {
                throw new ArgumentException("ExistingFiles takes one of its enum's values.", nameof(options));
            }

            if(this.options.ExistingFiles == ExistingCacheFiles.MoveAside && Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(this.options.CacheRoot))) == null)
            {
                throw new ArgumentException(Invariant($"The cache root {this.options.CacheRoot} has no parent folder to move its files aside into."), nameof(options));
            }
            if(this.options.DryRun)
            {
                string storeFolder = (this.options.Store as LocalDirectoryBackupStore)?.Location;
                CacheFolders.ThrowIfDryRunFolderInvalid(this.options.DryRunFolder, this.options.CacheRoot, this.options.StagingFolder, storeFolder);
            }
        }

        /// <summary>
        /// Restores the cache root from a backup. A backup that fails a check, a cache in use, or a cancellation before the files are swapped leaves the cache as it was;
        /// a failure while they are swapped leaves the marker, so nothing starts on the cache until a restore finishes. A dry run neither asks whether the cache is in use nor touches it.
        /// </summary>
        /// <param name="backupName">The backup's name, one the store lists</param>
        /// <param name="cancellationToken">Cancellation token; once the files are being swapped the restore runs to its end</param>
        /// <returns>What the restore did, or for a dry run what a real one would do to the cache</returns>
        /// <exception cref="ArgumentException">The name is no backup's, or the store holds no backup of that name</exception>
        /// <exception cref="InvalidOperationException">The in-use checker reports the cache in use, the cache's owner holds <c>owner.lock</c>, an archive file is open (seen on Windows only),
        /// or a compaction, backup, restore or unpack holds the root's lock</exception>
        /// <exception cref="InvalidDataException">The backup is damaged, differs from its manifest, or holds no <c>metadata.json</c> this package accepts</exception>
        /// <exception cref="IOException">The store cannot be read, or a file cannot be moved into the cache; during the swap the marker stays</exception>
        public async Task<CacheRestoreReport> RestoreAsync(string backupName, CancellationToken cancellationToken = default)
        {
            LoggedRefusal refusal = new(this.options.CacheRoot, "the restore", reason => this.options.Logger.RestoreRefused(this.options.CacheRoot, backupName, reason));
            try
            {
                this.options.Logger.RestoreStarted(this.options.CacheRoot, backupName, this.options.Store, this.options.ExistingFiles, this.options.DryRun);
                return await this.RunRestoreAsync(backupName, refusal, cancellationToken).ConfigureAwait(false);
            }
            catch(OperationCanceledException) when(cancellationToken.IsCancellationRequested)
            {
                this.options.Logger.RestoreCanceled(this.options.CacheRoot, backupName);
                throw;
            }
            catch(Exception ex) when(!refusal.IsNotedRefusal(ex))
            {
                this.options.Logger.RestoreFailed(this.options.CacheRoot, backupName, ex);
                throw;
            }
        }

        private static void TryDeleteDirectory(string directory)
        {
            try
            {
                if(Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
            catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException)
            {
                // the next restore deletes what is left in the staging folder
            }
        }

        /// <summary>
        /// Restores the cache root from a backup, as <see cref="RestoreAsync"/> says
        /// </summary>
        /// <param name="backupName">The backup's name</param>
        /// <param name="refusal">Logs each refusal where it is thrown and notes it</param>
        /// <param name="cancellationToken">Cancellation token</param>
        private async Task<CacheRestoreReport> RunRestoreAsync(string backupName, LoggedRefusal refusal, CancellationToken cancellationToken)
        {
            // the name becomes a folder name in the staging and dry run folders
            if(!BackupName.IsValid(backupName))
            {
                throw refusal.Refuse(new ArgumentException(Invariant($"{backupName} is not a backup's name (yyyyMMddTHHmmss, UTC)."), nameof(backupName)));
            }

            IReadOnlyList<string> backups = await this.options.Store.ListAsync(cancellationToken).ConfigureAwait(false);
            if(!backups.Contains(backupName, StringComparer.Ordinal))
            {
                throw refusal.Refuse(
                    new ArgumentException(
                        Invariant($"{this.options.Store.Location} holds no backup named {backupName}; it holds {(backups.Count == 0 ? "none" : string.Join(", ", backups))}."),
                        nameof(backupName)));
            }

            if(this.options.DryRun)
            {
                return await this.DryRunAsync(backupName, cancellationToken).ConfigureAwait(false);
            }

            this.ThrowIfInUse(refusal);
            Directory.CreateDirectory(this.options.CacheRoot);
            using(refusal.TakeLock())
            using(this.TakeOwnerLock(refusal))
            {
                // a marker left by a stopped restore stays until a restore finishes, since the cache it guards may be half swapped
                bool markerWasLeft = CacheRestoreMarker.Exists(this.options.CacheRoot);
                string restoreDirectory = Path.Combine(this.options.StagingFolder, backupName + RestoreDirectorySuffix);
                DateTime startUtc = this.options.Clock.GetUtcNow().UtcDateTime;
                string movedAsideFolder = this.GetMovedAsideFolder(startUtc);
                BackupManifest manifest;
                RestoreProgressTeller progress = new(this.options.Progress, this.options.Clock);

                // only a staging folder this run creates is deleted after it: one that was there may be the caller's, shared, or a link to another drive
                bool createsStagingFolder = !Directory.Exists(this.options.StagingFolder);
                try
                {
                    CacheRestoreMarker.Write(this.options.CacheRoot, backupName, startUtc);

                    // a client started before the marker was written would not have seen it
                    this.ThrowIfInUse(refusal);
                    this.DeleteLeftRestoreDirectories();
                    Directory.CreateDirectory(restoreDirectory);
                    manifest = await this.UnpackCheckedAsync(backupName, restoreDirectory, progress, cancellationToken).ConfigureAwait(false);
                    if(movedAsideFolder != null && Path.Exists(movedAsideFolder))
                    {
                        throw refusal.Refuse(new IOException(Invariant($"{movedAsideFolder} already exists, so the cache's files cannot be moved aside into it; restore again a second later.")));
                    }

                    // asked again last, for a client that started before the marker and opened archive files while the backup was unpacked
                    this.ThrowIfInUse(refusal);
                }
                catch
                {
                    TryDeleteDirectory(restoreDirectory);
                    this.DeleteCreatedStagingFolder(createsStagingFolder);

                    if(!markerWasLeft)
                    {
                        TryDeleteMarker(this.options.CacheRoot);
                    }

                    throw;
                }

                progress.ReportPhase(CacheRestorePhase.SwappingIn);
                this.options.Logger.SwappingIn(backupName, this.options.CacheRoot, this.options.ExistingFiles);
                CacheRestoreReport report = this.SwapIn(backupName, restoreDirectory, manifest, movedAsideFolder);

                // the cache is whole, so it may be used again; what is left in staging is the next restore's to delete
                CacheRestoreMarker.Delete(this.options.CacheRoot);
                TryDeleteDirectory(restoreDirectory);
                report.StagingFolderLeft = this.DeleteCreatedStagingFolder(createsStagingFolder);
                this.options.Logger.Restored(this.options.CacheRoot, backupName, report.FileCount, report.FilesDeleted, report.DayFilesKept, report.FilesMovedAside);
                return report;
            }
        }

        /// <summary>
        /// Deletes the marker after a restore that left the cache as it was; the restore's own failure is the one thrown
        /// </summary>
        private static void TryDeleteMarker(string cacheRoot)
        {
            try
            {
                CacheRestoreMarker.Delete(cacheRoot);
            }
            catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException)
            {
                // the cache is as it was; the marker keeps it closed until it is deleted or a restore finishes
            }
        }

        /// <summary>
        /// Gets whether a cache file is an archive file or a temporary one, which a restore deletes whatever its month: the backup's archive files must be the only ones read
        /// </summary>
        private static bool IsArchiveOrTemporaryFile(string path)
        {
            return ArchiveFileName.IsArchiveFile(path) || path.EndsWith(ArchiveFileName.TemporaryFileExtension, StringComparison.Ordinal);
        }

        private static bool IsDayFile(string path)
        {
            return DayFileName.IsDayFile(path);
        }

        private static int CountFiles(string entry)
        {
            return Directory.Exists(entry) ? Directory.EnumerateFiles(entry, "*", SearchOption.AllDirectories).Count() : 1;
        }

        private static string ToPath(string folder, BackupManifestFile file)
        {
            return Path.Combine(folder, Path.Combine(file.RelativePath.Split('/')));
        }

        /// <summary>
        /// Unpacks and checks the backup into its folder under the dry run folder, replacing an earlier dry run of it, and counts what a real restore would delete from the cache and keep there.
        /// Nothing in the cache changes, so it may be in use.
        /// </summary>
        private async Task<CacheRestoreReport> DryRunAsync(string backupName, CancellationToken cancellationToken)
        {
            string restoreDirectory = Path.Combine(this.options.DryRunFolder, backupName);
            if(Directory.Exists(restoreDirectory))
            {
                Directory.Delete(restoreDirectory, recursive: true);
                this.options.Logger.EarlierDryRunDeleted(restoreDirectory);
            }

            Directory.CreateDirectory(restoreDirectory);
            try
            {
                BackupManifest manifest = await this.UnpackCheckedAsync(
                    backupName,
                    restoreDirectory,
                    new RestoreProgressTeller(this.options.Progress, this.options.Clock),
                    cancellationToken).ConfigureAwait(false);

                // the cache may change under the count, since it may be in use
                string movedAsideFolder = this.GetMovedAsideFolder(this.options.Clock.GetUtcNow().UtcDateTime);
                int clearedFileCount = Directory.Exists(this.options.CacheRoot) ? this.ListClearedEntries().Sum(CountFiles) : 0;
                CacheRestoreReport report;
                if(this.options.ExistingFiles != ExistingCacheFiles.Keep)
                {
                    report = new CacheRestoreReport(
                        backupName,
                        manifest.FileCount,
                        manifest.TotalBytes,
                        dryRun: true,
                        restoreDirectory,
                        this.options.ExistingFiles == ExistingCacheFiles.Delete ? clearedFileCount : 0,
                        0,
                        this.options.ExistingFiles == ExistingCacheFiles.MoveAside ? clearedFileCount : 0,
                        movedAsideFolder);
                }
                else
                {
                    int deletedFileCount = Directory.Exists(this.options.CacheRoot)
                        ? Directory.EnumerateFiles(this.options.CacheRoot, "*", SearchOption.AllDirectories).Count(IsArchiveOrTemporaryFile)
                        : 0;
                    int keptDayFileCount = manifest.Files.Select(file => ToPath(this.options.CacheRoot, file)).Count(path => IsDayFile(path) && File.Exists(path));
                    report = new CacheRestoreReport(backupName, manifest.FileCount, manifest.TotalBytes, dryRun: true, restoreDirectory, deletedFileCount, keptDayFileCount, 0, null);
                }

                this.options.Logger.DryRunDone(backupName, restoreDirectory, report.FilesDeleted, report.DayFilesKept, report.FilesMovedAside);
                return report;
            }
            catch
            {
                TryDeleteDirectory(restoreDirectory);
                throw;
            }
        }

        private void ThrowIfInUse(LoggedRefusal refusal)
        {
            if(this.options.InUseChecker?.IsInUse() == true)
            {
                throw refusal.Refuse(
                    new InvalidOperationException(Invariant($"{this.options.CacheRoot} is in use, as its in-use checker reports, so it was not restored; stop what uses it and restore again.")));
            }

            List<string> heldArchiveFiles = this.ListHeldArchiveFiles();
            if(heldArchiveFiles.Count > 0)
            {
                throw refusal.Refuse(
                    new InvalidOperationException(Invariant($"{this.options.CacheRoot} is in use: {heldArchiveFiles.Count} archive file(s) are open, as a running cached client keeps them, so it ")
                        + Invariant($"was not restored; stop what uses it and restore again. ")
                        + Invariant($"Open: {string.Join(", ", heldArchiveFiles.Take(5))}{(heldArchiveFiles.Count > 5 ? ", ..." : string.Empty)}")));
            }
        }

        /// <summary>
        /// Lists the cache's archive files something holds open, each found by an open that shares nothing. A running cached client keeps the archive files it reads open;
        /// where the system does not lock files for other processes, none is found.
        /// </summary>
        private List<string> ListHeldArchiveFiles()
        {
            List<string> heldArchiveFiles = new();
            if(!Directory.Exists(this.options.CacheRoot))
            {
                return heldArchiveFiles;
            }

            foreach(string archiveFilePath in ArchiveFileName.ListArchiveFiles(this.options.CacheRoot, SearchOption.AllDirectories))
            {
                try
                {
                    using(new FileStream(archiveFilePath, FileMode.Open, FileAccess.Read, FileShare.None))
                    {
                    }
                }
                catch(IOException ex) when(ex is not FileNotFoundException && ex is not DirectoryNotFoundException)
                {
                    heldArchiveFiles.Add(Path.GetRelativePath(this.options.CacheRoot, archiveFilePath));
                }
            }

            return heldArchiveFiles;
        }

        /// <summary>
        /// Takes the cache's owner lock for the run, so no cached client opens as its owner while the cache is replaced, refusing when its owner holds it
        /// </summary>
        private CacheOwnerLock TakeOwnerLock(LoggedRefusal refusal)
        {
            try
            {
                return CacheOwnerLock.Open(this.options.CacheRoot);
            }
            catch(IOException ex)
            {
                throw refusal.Refuse(
                    new InvalidOperationException(
                        Invariant($"{this.options.CacheRoot} is in use: its owner, a cached client, holds {CacheOwnerLock.FileName}, so it was not restored; stop what uses it and restore again."),
                        ex));
            }
        }

        /// <summary>
        /// Unpacks the backup into the restore directory, every part of it, checking every file against its part's manifest, each tar against its stored SHA-256, the parts against each other
        /// and the backup's <c>metadata.json</c> against what this package accepts
        /// </summary>
        /// <returns>The backup's manifest, its parts' files together</returns>
        private async Task<BackupManifest> UnpackCheckedAsync(string backupName, string restoreDirectory, RestoreProgressTeller progress, CancellationToken cancellationToken)
        {
            this.options.Logger.Unpacking(backupName, restoreDirectory);
            int partCount = await this.options.Store.GetPartCountAsync(backupName, cancellationToken).ConfigureAwait(false);
            if(partCount < 1)
            {
                throw new InvalidDataException(Invariant($"{this.options.Store.Location} says the backup {backupName} has {partCount} parts."));
            }

            long? splitBackupBytes = partCount > 1 && progress.IsTelling ? await this.MeasureSplitBackupBytesAsync(backupName, partCount, cancellationToken).ConfigureAwait(false) : null;
            BackupManifest backupManifest = null;
            HashSet<string> heldPaths = new(StringComparer.OrdinalIgnoreCase);
            for(int part = 1; part <= partCount; ++part)
            {
                string partLabel = partCount == 1 ? Invariant($"The backup {backupName}") : Invariant($"Part {part} of the backup {backupName}");
                string expectedSha256 = await this.options.Store.GetSha256Async(backupName, part, cancellationToken).ConfigureAwait(false);
                Stream tarStream = await this.options.Store.OpenReadAsync(backupName, part, cancellationToken).ConfigureAwait(false);
                BackupManifest partManifest;
                ByteProgress readProgress = progress.StartReading(tarStream, partCount, splitBackupBytes);
                HashingReadStream hashingStream = new(tarStream, onBytesRead: readProgress == null ? null : readProgress.Add);
                await using(hashingStream.ConfigureAwait(false))
                {
                    partManifest = await BackupTar.ReadAsync(hashingStream, restoreDirectory, cancellationToken, heldPaths).ConfigureAwait(false);
                    if(BackupName.Format(partManifest.RunStartUtc) != backupName)
                    {
                        throw new InvalidDataException(Invariant($"{partLabel} holds the manifest of the backup started {partManifest.RunStartUtc:yyyy-MM-dd HH:mm:ss} UTC."));
                    }

                    BackupTar.ThrowIfNotThePart(partManifest, partLabel, part, partCount);
                    progress.FinishReading(hashingStream.BytesRead);
                    string sha256 = hashingStream.GetHashHex();
                    if(!string.Equals(sha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException(Invariant($"{partLabel} has SHA-256 {sha256}, but was stored with {expectedSha256}."));
                    }
                }

                if(backupManifest == null)
                {
                    backupManifest = partManifest;
                }
                else
                {
                    backupManifest.Files.AddRange(partManifest.Files);
                    backupManifest.FileCount += partManifest.FileCount;
                    backupManifest.TotalBytes += partManifest.TotalBytes;
                }
            }

            if(CacheMetadata.Read(restoreDirectory) == null)
            {
                throw new InvalidDataException(Invariant($"The backup {backupName} holds no {CacheMetadata.FileName}, so it is no backup of a cache this package wrote."));
            }

            this.options.Logger.BackupChecked(backupName, backupManifest.FileCount, backupManifest.TotalBytes);
            return backupManifest;
        }

        /// <summary>
        /// Gets the bytes of a split backup's parts together, for the progress, from what each part's stream tells, or <c>null</c> when one does not tell or cannot be opened
        /// </summary>
        private async Task<long?> MeasureSplitBackupBytesAsync(string backupName, int partCount, CancellationToken cancellationToken)
        {
            long backupBytes = 0;
            for(int part = 1; part <= partCount; ++part)
            {
                try
                {
                    Stream tarStream = await this.options.Store.OpenReadAsync(backupName, part, cancellationToken).ConfigureAwait(false);
                    await using(tarStream.ConfigureAwait(false))
                    {
                        if(!tarStream.CanSeek)
                        {
                            return null;
                        }

                        backupBytes += tarStream.Length;
                    }
                }
                catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException || ex is NotSupportedException)
                {
                    // a part that cannot be opened fails the reading that follows, which says why
                    return null;
                }
            }

            return backupBytes;
        }

        /// <summary>
        /// Clears the cache root as <see cref="CacheRestoreOptions.ExistingFiles"/> says, then moves the backup's files in; with <see cref="ExistingCacheFiles.Keep"/> a day file the cache already
        /// holds is kept, being the same file or a later download of the day
        /// </summary>
        private CacheRestoreReport SwapIn(string backupName, string restoreDirectory, BackupManifest manifest, string movedAsideFolder)
        {
            int deletedFileCount = 0;
            int movedAsideFileCount = 0;
            if(this.options.ExistingFiles == ExistingCacheFiles.Keep)
            {
                foreach(string cacheFilePath in Directory.EnumerateFiles(this.options.CacheRoot, "*", SearchOption.AllDirectories).Where(IsArchiveOrTemporaryFile).ToList())
                {
                    File.Delete(cacheFilePath);
                    ++deletedFileCount;
                }
            }
            else
            {
                if(movedAsideFolder != null)
                {
                    Directory.CreateDirectory(movedAsideFolder);
                }

                foreach(string entry in this.ListClearedEntries())
                {
                    int entryFileCount = CountFiles(entry);
                    string movedAsidePath = movedAsideFolder == null ? null : Path.Combine(movedAsideFolder, Path.GetFileName(entry));
                    if(Directory.Exists(entry))
                    {
                        if(movedAsidePath == null)
                        {
                            Directory.Delete(entry, recursive: true);
                        }
                        else
                        {
                            Directory.Move(entry, movedAsidePath);
                        }
                    }
                    else if(movedAsidePath == null)
                    {
                        File.Delete(entry);
                    }
                    else
                    {
                        File.Move(entry, movedAsidePath);
                    }

                    if(movedAsidePath == null)
                    {
                        deletedFileCount += entryFileCount;
                    }
                    else
                    {
                        movedAsideFileCount += entryFileCount;
                    }
                }
            }

            int keptDayFileCount = 0;
            foreach(BackupManifestFile file in manifest.Files)
            {
                string cacheFilePath = ToPath(this.options.CacheRoot, file);
                if(IsDayFile(cacheFilePath) && File.Exists(cacheFilePath))
                {
                    ++keptDayFileCount;
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(cacheFilePath));
                File.Move(ToPath(restoreDirectory, file), cacheFilePath, overwrite: true);
            }

            return new CacheRestoreReport(
                backupName,
                manifest.FileCount,
                manifest.TotalBytes,
                dryRun: false,
                this.options.CacheRoot,
                deletedFileCount,
                keptDayFileCount,
                movedAsideFileCount,
                movedAsideFolder);
        }

        /// <summary>
        /// Gets the folder the cache's files are moved aside into, beside the cache root and named by the restore's start, or <c>null</c> unless they are moved aside
        /// </summary>
        private string GetMovedAsideFolder(DateTime startUtc)
        {
            if(this.options.ExistingFiles != ExistingCacheFiles.MoveAside)
            {
                return null;
            }

            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(this.options.CacheRoot));
            return root + ".bak_" + BackupName.Format(startUtc);
        }

        /// <summary>
        /// Lists the cache root's files and folders a clean restore clears: everything but the root's locks and the restore's marker
        /// </summary>
        private List<string> ListClearedEntries()
        {
            return Directory.EnumerateFileSystemEntries(this.options.CacheRoot)
                .Where(entry => !CacheRootLock.IsLockFile(entry) && !string.Equals(Path.GetFileName(entry), CacheRestoreMarker.FileName, StringComparison.Ordinal))
                .ToList();
        }

        /// <summary>
        /// Deletes the staging folder when this run created it, and logs it when files are left in it
        /// </summary>
        private LeftFolder DeleteCreatedStagingFolder(bool createdByTheRun)
        {
            LeftFolder left = BackupFolders.DeleteCreatedFolder(this.options.StagingFolder, createdByTheRun);
            if(left != null)
            {
                this.options.Logger.RestoreStagingFolderLeft(left.Path, left.FileCount, left.TotalBytes);
            }

            return left;
        }

        /// <summary>
        /// Deletes what a restore that did not finish left in the staging folder, and nothing else there
        /// </summary>
        private void DeleteLeftRestoreDirectories()
        {
            Directory.CreateDirectory(this.options.StagingFolder);
            foreach(string directory in Directory.EnumerateDirectories(this.options.StagingFolder, "*" + RestoreDirectorySuffix).ToList())
            {
                if(BackupName.IsValid(Path.GetFileName(directory)[..^RestoreDirectorySuffix.Length]))
                {
                    Directory.Delete(directory, recursive: true);
                    this.options.Logger.RestoreFolderDeleted(directory);
                }
            }
        }

        /// <summary>
        /// Tells a restore's progress, when a handler is set: its reading of the backup's tar, then its swap
        /// </summary>
        private sealed class RestoreProgressTeller
        {
            private readonly IProgress<CacheRestoreProgress> progress;

            private readonly TimeProvider clock;

            private readonly long startTimestamp;

            private long bytesDone;

            /// <summary>
            /// The bytes of the parts read before the one being read
            /// </summary>
            private long earlierPartBytes;

            private long? plannedBytes;

            private readonly PaceWindow pace = new();

            public RestoreProgressTeller(IProgress<CacheRestoreProgress> progress, TimeProvider clock)
            {
                this.progress = progress;
                this.clock = clock;
                this.startTimestamp = clock.GetTimestamp();
            }

            /// <summary>
            /// Gets whether a handler is told the progress.
            /// </summary>
            public bool IsTelling => this.progress != null;

            /// <summary>
            /// Tells the reading of a part's start, with the bytes planned: the tar's size, when its stream tells it, for a backup of one tar, and the parts' sizes together for a split one
            /// </summary>
            /// <param name="tarStream">The part's stream</param>
            /// <param name="partCount">The number of parts the backup has</param>
            /// <param name="splitBackupBytes">The bytes of a split backup's parts together, or <c>null</c> when not known</param>
            /// <returns>The counter of the part's bytes read, or <c>null</c> with no handler</returns>
            public ByteProgress StartReading(Stream tarStream, int partCount, long? splitBackupBytes)
            {
                if(this.progress == null)
                {
                    return null;
                }

                long? partBytes;
                try
                {
                    partBytes = tarStream.CanSeek ? tarStream.Length : null;
                }
                catch(Exception ex) when(ex is NotSupportedException || ex is IOException)
                {
                    partBytes = null;
                }

                this.earlierPartBytes = this.bytesDone;
                this.plannedBytes = partCount == 1 ? partBytes : splitBackupBytes;
                this.ReportPhase(CacheRestorePhase.ReadingBackup);
                return new ByteProgress(partBytes, done =>
                {
                    this.bytesDone = this.earlierPartBytes + done;
                    this.ReportPhase(CacheRestorePhase.ReadingBackup);
                });
            }

            /// <summary>
            /// Counts the whole part as read, once it is
            /// </summary>
            public void FinishReading(long bytesRead)
            {
                this.bytesDone = this.earlierPartBytes + bytesRead;
            }

            /// <summary>
            /// Tells where the restore is, the bytes read so far included
            /// </summary>
            public void ReportPhase(CacheRestorePhase phase)
            {
                if(this.progress != null)
                {
                    TimeSpan elapsed = this.clock.GetElapsedTime(this.startTimestamp);
                    this.pace.Add(elapsed, this.bytesDone);
                    TimeSpan? remaining = this.plannedBytes.HasValue ? this.pace.Remaining(this.bytesDone, this.plannedBytes.Value) : null;
                    ProgressMath.ReportIgnoringErrors(this.progress, new CacheRestoreProgress(phase, this.bytesDone, this.plannedBytes, elapsed, remaining));
                }
            }
        }
    }
}
