using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Backup;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.Caching.Common;
using Databento.CSharpApiClient.Caching.Logging;
using Databento.CSharpApiClient.Caching.Progress;
using Databento.CSharpApiClient.Caching.Verify;

using Microsoft.Extensions.Logging;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// Reads a cache's files and reports the ones it cannot read, or that do not hold what they should: every day file in its day folders, and the full file and delta of each group's
    /// current archive version, the files the cache serves. It changes nothing: a file that fails is left as it is, and its day is the caller's to download again, after deleting a bad
    /// day file, or compacting the cache, which leaves an unreadable day file out of the archive. A run holds the cache root's lock, so no compaction, backup, restore or unpack moves files
    /// under it, and it refuses a cache being restored.
    /// </summary>
    public sealed class DatabentoCacheVerifier
    {
        private readonly CacheVerifierOptions options;

        /// <summary>
        /// Creates a verifier
        /// </summary>
        /// <param name="options">Run settings, copied: a later change to them does not reach the verifier</param>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is <c>null</c></exception>
        /// <exception cref="ArgumentException">The cache root is not given, or the first day is after the last</exception>
        /// <exception cref="ArgumentOutOfRangeException"><see cref="CacheVerifierOptions.MaxParallelFolders"/> is below 1</exception>
        public DatabentoCacheVerifier(CacheVerifierOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);

            this.options = new CacheVerifierOptions
            {
                CacheRoot = options.CacheRoot,
                Dataset = options.Dataset,
                Schema = options.Schema,
                FirstDay = options.FirstDay,
                LastDay = options.LastDay,
                CountsOnly = options.CountsOnly,
                BackupStore = options.BackupStore,
                MaxParallelFolders = options.MaxParallelFolders,
                Logger = NonThrowingLogger.Wrap(options.Logger),
                Progress = options.Progress,
            };
            ArgumentException.ThrowIfNullOrEmpty(this.options.CacheRoot, nameof(options));
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(this.options.MaxParallelFolders, nameof(options));
            if(this.options.FirstDay.HasValue && this.options.LastDay.HasValue && this.options.FirstDay.Value > this.options.LastDay.Value)
            {
                throw new ArgumentException(Invariant($"FirstDay {this.options.FirstDay:yyyy-MM-dd} is after LastDay {this.options.LastDay:yyyy-MM-dd}."), nameof(options));
            }
        }

        /// <summary>
        /// Gets or sets the clock of the run's elapsed time, so a test drives it.
        /// </summary>
        internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;

        /// <summary>
        /// Reads the files in scope, holding the root's lock file <c>cache.lock</c> while it does, then each backup of <see cref="CacheVerifierOptions.BackupStore"/>.
        /// A canceled run returns what it found until then, with <see cref="CacheVerifyReport.Canceled"/> set.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token; checked between files and between an archive file's symbol-days</param>
        /// <returns>What the run read, and the files that failed</returns>
        /// <exception cref="DirectoryNotFoundException">The cache root does not exist</exception>
        /// <exception cref="InvalidOperationException">A restore of the cache is in progress, or was stopped before it finished; another compaction, backup, restore or unpack holds the root's lock;
        /// or the root holds files but no <c>metadata.json</c></exception>
        /// <exception cref="InvalidDataException">The root's <c>metadata.json</c> is not one this package accepts</exception>
        public async Task<CacheVerifyReport> VerifyAsync(CancellationToken cancellationToken = default)
        {
            LoggedRefusal refusal = new(this.options.CacheRoot, "the verify", reason => this.options.Logger.VerifyRefused(this.options.CacheRoot, reason));
            try
            {
                return await this.RunVerifyAsync(refusal, cancellationToken).ConfigureAwait(false);
            }
            catch(Exception ex) when(!refusal.IsNotedRefusal(ex) && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                this.options.Logger.VerifyFailed(this.options.CacheRoot, ex);
                throw;
            }
        }

        private async Task<CacheVerifyReport> RunVerifyAsync(LoggedRefusal refusal, CancellationToken cancellationToken)
        {
            refusal.ThrowIfRestoring();
            if(!Directory.Exists(this.options.CacheRoot))
            {
                throw refusal.Refuse(new DirectoryNotFoundException(Invariant($"The cache root {this.options.CacheRoot} does not exist.")));
            }

            CacheVerifyReport report = new(this.options.CountsOnly);
            CacheMetadata metadata = CacheMetadata.Read(this.options.CacheRoot);
            if(metadata == null && Directory.EnumerateFileSystemEntries(this.options.CacheRoot).Any(entry => !CacheRootLock.IsLockFile(entry)))
            {
                throw refusal.Refuse(new InvalidOperationException(Invariant($"{this.options.CacheRoot} holds files but no {CacheMetadata.FileName}, so it is no cache this package wrote.")));
            }

            this.options.Logger.VerifyStarted(this.options.CacheRoot, this.options.CountsOnly ? " (counts only)" : string.Empty);
            int foldersChecked = 0;
            try
            {
                if(metadata != null)
                {
                    using(refusal.TakeLock())
                    {
                        refusal.ThrowIfRestoring();
                        foldersChecked = await this.VerifyFoldersAsync(new VerifyRun(this.options, metadata.DayCutoff, report), cancellationToken).ConfigureAwait(false);
                    }
                }

                if(this.options.BackupStore != null)
                {
                    await this.VerifyBackupsAsync(report, cancellationToken).ConfigureAwait(false);
                }
            }
            catch(OperationCanceledException) when(cancellationToken.IsCancellationRequested)
            {
                report.RunCanceled();
            }

            if(report.Canceled)
            {
                this.options.Logger.VerifyCanceled(this.options.CacheRoot, foldersChecked);
            }
            else if(this.options.Logger.IsEnabled(LogLevel.Information))
            {
                this.options.Logger.VerifyFinished(this.options.CacheRoot, report.DayFilesChecked, report.ArchiveFilesChecked, report.BackupsChecked, report.GetFailureCount());
            }

            return report;
        }

        private async Task<int> VerifyFoldersAsync(VerifyRun run, CancellationToken cancellationToken)
        {
            List<MonthFolder> monthFolders = MonthFolders.Enumerate(
                    this.options.CacheRoot,
                    dataset => this.options.Dataset == null || string.Equals(dataset, this.options.Dataset, StringComparison.Ordinal),
                    schema => this.options.Schema == null || string.Equals(schema, this.options.Schema, StringComparison.Ordinal))
                .Where(folder => run.IsMonthInRange(folder.Month))
                .ToList();
            int foldersChecked = 0;
            long startTimestamp = this.TimeProvider.GetTimestamp();
            ParallelOptions parallelOptions = new()
            {
                MaxDegreeOfParallelism = this.options.MaxParallelFolders,
                CancellationToken = cancellationToken,
            };
            await Parallel.ForEachAsync(monthFolders, parallelOptions, async (folder, folderCancellationToken) =>
            {
                string relativeDirectory = Path.GetRelativePath(this.options.CacheRoot, folder.DirectoryPath);
                try
                {
                    await folder.Handler.VerifyAsync(folder, run, folderCancellationToken).ConfigureAwait(false);
                }
                catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException)
                {
                    // the folder could not be listed; the files it lists are reported one by one
                    run.Report.Fail(CacheVerifyFileKind.DayFile, relativeDirectory, Invariant($"the folder could not be listed: {ex.Message}"));
                    this.options.Logger.VerifyFileFailed(relativeDirectory, ex.Message);
                }

                int checkedNow = Interlocked.Increment(ref foldersChecked);
                ProgressMath.ReportIgnoringErrors(
                    this.options.Progress,
                    new CacheVerifyProgress(relativeDirectory, checkedNow, monthFolders.Count, run.Report.GetFailureCount(), this.TimeProvider.GetElapsedTime(startTimestamp)));
            }).ConfigureAwait(false);
            return foldersChecked;
        }

        private async Task VerifyBackupsAsync(CacheVerifyReport report, CancellationToken cancellationToken)
        {
            IReadOnlyList<string> backupNames = await this.options.BackupStore.ListAsync(cancellationToken).ConfigureAwait(false);
            foreach(string backupName in backupNames)
            {
                cancellationToken.ThrowIfCancellationRequested();
                report.BackupChecked();
                string problem;
                try
                {
                    problem = await this.FindBackupProblemAsync(backupName, cancellationToken).ConfigureAwait(false);
                }
                catch(Exception ex) when(ex is not OperationCanceledException)
                {
                    problem = ex.Message;
                }

                if(problem != null)
                {
                    report.Fail(CacheVerifyFileKind.Backup, backupName, problem);
                    this.options.Logger.VerifyFileFailed(backupName, problem);
                }
            }
        }

        private async Task<string> FindBackupProblemAsync(string backupName, CancellationToken cancellationToken)
        {
            int partCount = await this.options.BackupStore.GetPartCountAsync(backupName, cancellationToken).ConfigureAwait(false);
            HashSet<string> heldPaths = partCount == 1 ? null : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for(int part = 1; part <= partCount; ++part)
            {
                string storedSha256 = await this.options.BackupStore.GetSha256Async(backupName, part, cancellationToken).ConfigureAwait(false);
                Stream tarStream = await this.options.BackupStore.OpenReadAsync(backupName, part, cancellationToken).ConfigureAwait(false);
                string readSha256;

                // read as a tar in the one pass that hashes it, so a file differing from its manifest, or a part the store lost after the last it keeps, is found as a restore finds it
                HashingReadStream hashingStream = new(tarStream);
                await using(hashingStream.ConfigureAwait(false))
                {
                    try
                    {
                        BackupManifest manifest = await BackupTar.ReadAsync(hashingStream, extractFolder: null, cancellationToken, heldPaths).ConfigureAwait(false);
                        BackupTar.ThrowIfNotThePart(manifest, partCount == 1 ? "The backup" : Invariant($"Part {part}"), part, partCount);
                    }
                    catch(InvalidDataException ex)
                    {
                        return partCount == 1 ? ex.Message : Invariant($"part {part} of its {partCount}: {ex.Message}");
                    }

                    readSha256 = hashingStream.GetHashHex();
                }

                if(!string.Equals(readSha256, storedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    return partCount == 1
                        ? Invariant($"its SHA-256 is {readSha256}, not the {storedSha256} it was stored with.")
                        : Invariant($"part {part} of its {partCount} has SHA-256 {readSha256}, not the {storedSha256} it was stored with.");
                }
            }

            return null;
        }
    }
}
