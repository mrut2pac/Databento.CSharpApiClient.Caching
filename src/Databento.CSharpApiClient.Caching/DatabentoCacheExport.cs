using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.Caching.Export;
using Databento.CSharpApiClient.Caching.Logging;
using Databento.CSharpApiClient.Caching.Progress;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// Exports a range of a cache to a folder as a Parquet dataset in Hive partition folders, which DuckDB, Spark and pandas read as a
    /// partitioned table. Each export is fresh and whole: it takes a snapshot of the cache when it starts and reads every symbol-day as the
    /// cached client serves it, from day files and archive files of either format. It takes no lock, so the cached client, compaction and
    /// backup carry on, and it never changes the cache. It deletes only files it can prove an export wrote. The cached client never reads
    /// an export.
    /// </summary>
    public sealed class DatabentoCacheExport
    {
        private static readonly Regex TimestampedFolderNamePattern = new(@"^(?:.+_)?\d{8}T\d{6}$", RegexOptions.CultureInvariant);

        private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        private readonly CacheExportOptions options;

        /// <summary>
        /// Creates an export
        /// </summary>
        /// <param name="options">Run settings, copied: a later change to them does not reach the export</param>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is <c>null</c></exception>
        /// <exception cref="ArgumentException">A setting is missing or out of range; the message names it</exception>
        public DatabentoCacheExport(CacheExportOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);

            this.options = new CacheExportOptions
            {
                CacheRoot = options.CacheRoot,
                ParentDirectory = options.ParentDirectory,
                OutputDirectoryMode = options.OutputDirectoryMode,
                Label = options.Label,
                Datasets = options.Datasets?.ToArray(),
                Schemas = options.Schemas?.ToArray(),
                Groups = options.Groups?.ToArray(),
                FirstDay = options.FirstDay,
                LastDay = options.LastDay,
                Partitioning = options.Partitioning,
                RowGroupSize = options.RowGroupSize,
                Compression = options.Compression,
                CompressionLevel = options.CompressionLevel,
                Clock = options.Clock,
                Logger = options.Logger == null ? null : NonThrowingLogger.Wrap(options.Logger),
                Progress = options.Progress,
            };
            this.options.Validate();
        }

        /// <summary>
        /// Gets or sets what is told once each group-month is exported, so a test can act between them.
        /// </summary>
        internal Action OnGroupMonthExported { get; set; }

        /// <summary>
        /// Exports the range into a folder of <see cref="CacheExportOptions.ParentDirectory"/> chosen by
        /// <see cref="CacheExportOptions.OutputDirectoryMode"/>. A file whose cache files are gone, changed since the start or unreadable is
        /// left out, named in the report and the manifest, and the rest is published. A failed or canceled export deletes the files it wrote.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token; checked between symbol-days</param>
        /// <returns>What the export wrote and left out, and where</returns>
        /// <exception cref="DirectoryNotFoundException">The cache root, or <see cref="CacheExportOptions.ParentDirectory"/>, does not exist</exception>
        /// <exception cref="ArgumentException">The export's folder would be the cache root, hold it or sit inside it</exception>
        /// <exception cref="InvalidOperationException">A restore of the cache is in progress, was stopped before it finished, or started
        /// during the export; the root holds files but no <c>metadata.json</c>; or a <see cref="OutputDirectoryMode.Fixed"/> folder holds a
        /// file no export of this version wrote</exception>
        /// <exception cref="IOException">Another export is writing the <see cref="OutputDirectoryMode.Fixed"/> folder, or a file of its
        /// previous export cannot be deleted, such as one held open; its manifest is kept, so a later run finishes the cleanup</exception>
        /// <exception cref="InvalidDataException">The root's <c>metadata.json</c> is not one this package accepts</exception>
        public async Task<CacheExportReport> ExportAsync(CancellationToken cancellationToken = default)
        {
            LoggedRefusal refusal = new(this.options.CacheRoot, "the export", reason => this.options.Logger.ExportRefused(this.options.CacheRoot, reason));
            try
            {
                return await this.RunExportAsync(refusal, cancellationToken).ConfigureAwait(false);
            }
            catch(Exception ex) when(!refusal.IsNotedRefusal(ex) && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                this.options.Logger.ExportFailed(this.options.CacheRoot, this.options.ParentDirectory, ex.Message, ex);
                throw;
            }
        }

        private static string ToManifestPath(string relativePath)
        {
            return relativePath.Replace(Path.DirectorySeparatorChar, '/');
        }

        /// <summary>
        /// Gets the text of the manifest's hash file: the manifest's SHA-256 in lower-case hex, two spaces and its name, as <c>sha256sum</c> writes it
        /// </summary>
        private static string HashFileText(byte[] manifestBytes)
        {
            return Convert.ToHexString(SHA256.HashData(manifestBytes)).ToLowerInvariant() + "  " + ExportPaths.ManifestFileName + "\n";
        }

        /// <summary>
        /// Tells where the export is as a group-month starts: by the bytes it reads while any are planned and not all are read, else by the group-months finished.
        /// The group-month starting is not done, so the percent stays under 100.
        /// </summary>
        private static CacheExportProgress StartingGroupMonth(
            ExportGroupMonth groupMonth,
            int groupMonthNumber,
            int plannedGroupMonths,
            long bytesDone,
            long plannedBytes,
            TimeSpan elapsed,
            PaceWindow bytesPace,
            PaceWindow groupMonthsPace)
        {
            bool byBytes = bytesDone < plannedBytes;
            long done = byBytes ? bytesDone : groupMonthNumber - 1;
            long total = byBytes ? plannedBytes : plannedGroupMonths;
            double percentDone = total <= 0 ? 0 : 100.0 * done / total;
            TimeSpan? estimatedRemaining = (byBytes ? bytesPace : groupMonthsPace).Remaining(done, total);
            return new CacheExportProgress(
                groupMonth.Dataset,
                groupMonth.Schema,
                groupMonth.Group,
                groupMonth.Year,
                groupMonth.Month,
                groupMonthNumber,
                plannedGroupMonths,
                bytesDone,
                plannedBytes,
                elapsed,
                percentDone,
                estimatedRemaining);
        }

        /// <summary>
        /// Deletes a stopped run's own files, never failing: what a failure leaves, the next run's cleanup finds by the journal
        /// </summary>
        private static void TryDeleteOwnFiles(ExportJournal journal, bool deleteFolder)
        {
            try
            {
                ExportJournal.DeleteFiles(journal.Folder, journal.Written.Append(ExportPaths.ManifestFileName));
                journal.CloseAndDelete();
                if(deleteFolder && !Directory.EnumerateFileSystemEntries(journal.Folder).Any())
                {
                    Directory.Delete(journal.Folder);
                }
            }
            catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException)
            {
                // the failure being reported matters more; the journal is left for the next run
            }
        }

        /// <summary>
        /// Reads a previous export's manifest and checks it is the one an export wrote: it matches the SHA-256 beside it, is of this format
        /// version, and lists only files inside the folder
        /// </summary>
        /// <returns>The files it lists, or <c>null</c> with why when there is a manifest that is not to be trusted; none when there is no
        /// manifest</returns>
        private static IReadOnlyList<ExportManifestFile> ReadPreviousManifest(string folder, out string distrustReason)
        {
            distrustReason = null;
            string manifestPath = Path.Combine(folder, ExportPaths.ManifestFileName);
            if(!File.Exists(manifestPath))
            {
                return Array.Empty<ExportManifestFile>();
            }

            try
            {
                byte[] manifestBytes = File.ReadAllBytes(manifestPath);
                string hashPath = Path.Combine(folder, ExportPaths.ManifestHashFileName);
                string expectedHashFileText = HashFileText(manifestBytes);
                if(!File.Exists(hashPath) || File.ReadAllText(hashPath) != expectedHashFileText)
                {
                    distrustReason = Invariant($"{manifestPath} does not match its SHA-256 in {ExportPaths.ManifestHashFileName}, so it is no manifest an export wrote as it is");
                    return null;
                }

                ExportManifest manifest = JsonSerializer.Deserialize<ExportManifest>(manifestBytes);
                if(manifest?.FormatVersion != ExportManifest.CurrentFormatVersion || manifest.Files == null || manifest.Files.Any(file => file?.RelativePath == null || !ExportJournal.IsInside(folder, file.RelativePath)))
                {
                    distrustReason = Invariant($"{manifestPath} is no manifest of this version");
                    return null;
                }

                return manifest.Files;
            }
            catch(Exception ex) when(ex is JsonException || ex is NotSupportedException || ex is IOException || ex is UnauthorizedAccessException)
            {
                distrustReason = Invariant($"{manifestPath} cannot be read: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Creates this run's folder, <c>&lt;Label&gt;_&lt;start&gt;</c>, a second later while the name is taken, and takes it with a new
        /// journal, which only one run can create
        /// </summary>
        private static ExportJournal ClaimTimestampedFolder(string directory, string label, DateTime startUtc)
        {
            for(DateTime time = startUtc; ; time = time.AddSeconds(1))
            {
                string folder = Path.Combine(directory, (label == null ? string.Empty : label + "_") + Invariant($"{time:yyyyMMddTHHmmss}"));
                if(Directory.Exists(folder) || File.Exists(folder))
                {
                    continue;
                }

                Directory.CreateDirectory(folder);
                try
                {
                    return ExportJournal.Open(folder, createNew: true);
                }
                catch(IOException) when(File.Exists(Path.Combine(folder, ExportJournal.FileName)))
                {
                    // another run claimed the folder between the check and the journal
                }
                catch
                {
                    TryDeleteEmptyFolder(folder);
                    throw;
                }
            }
        }

        private static void TryDeleteEmptyFolder(string folder)
        {
            try
            {
                if(Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                {
                    Directory.Delete(folder);
                }
            }
            catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException)
            {
                // an empty folder left harms nothing
            }
        }

        private async Task<CacheExportReport> RunExportAsync(LoggedRefusal refusal, CancellationToken cancellationToken)
        {
            TimeProvider clock = this.options.Clock;
            long startTimestamp = clock.GetTimestamp();
            DateTime startUtc = clock.GetUtcNow().UtcDateTime;
            refusal.ThrowIfRestoring();
            if(!Directory.Exists(this.options.CacheRoot))
            {
                throw refusal.Refuse(new DirectoryNotFoundException(Invariant($"The cache root {this.options.CacheRoot} does not exist.")));
            }

            if(!Directory.Exists(this.options.ParentDirectory))
            {
                throw refusal.Refuse(new DirectoryNotFoundException(Invariant($"The parent directory {this.options.ParentDirectory} does not exist.")));
            }

            string parentDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(this.options.ParentDirectory));
            this.ThrowIfOverlapsTheCache(refusal, parentDirectory);
            CacheMetadata metadata = CacheMetadata.Read(this.options.CacheRoot, markLegacyAsCurrent: false);
            if(metadata == null && Directory.EnumerateFileSystemEntries(this.options.CacheRoot).Any(entry => !CacheRootLock.IsLockFile(entry)))
            {
                throw refusal.Refuse(new InvalidOperationException(Invariant($"{this.options.CacheRoot} holds files but no {CacheMetadata.FileName}, so it is no cache this package wrote.")));
            }

            CacheExportReport report = new();
            bool timestamped = this.options.OutputDirectoryMode == OutputDirectoryMode.Timestamped;
            if(timestamped)
            {
                this.CleanIncompleteExports(parentDirectory, report);
            }

            using ExportJournal journal = timestamped ? ClaimTimestampedFolder(parentDirectory, this.options.Label, startUtc) : this.ClaimFixedFolder(refusal, parentDirectory);
            report.SetExportDirectory(journal.Folder);
            ExportRun run = new(journal.Folder, this.options.Partitioning, new ExportParquetSettings(this.options.RowGroupSize, this.options.Compression, this.options.CompressionLevel), this.options.Logger)
            {
                OnFileStarting = journal.Add,
            };

            try
            {
                IReadOnlyList<ExportGroupMonth> groupMonths = ExportListing.ListGroupMonths(this.options, metadata?.DayCutoff ?? CacheMetadata.UtcCutoff);
                this.options.Logger.ExportStarted(this.options.CacheRoot, journal.Folder, this.options.Partitioning, groupMonths.Count);
                long groupMonthsStartTimestamp = clock.GetTimestamp();
                long plannedBytes = groupMonths.Sum(ExportGroupMonth.EstimateBytes);
                long bytesDone = 0;
                int groupMonthNumber = 0;
                PaceWindow bytesPace = new();
                PaceWindow groupMonthsPace = new();
                foreach(ExportGroupMonth groupMonth in groupMonths)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    this.ThrowIfRestoreStarted();
                    CacheExportProgress starting = StartingGroupMonth(
                        groupMonth,
                        ++groupMonthNumber,
                        groupMonths.Count,
                        bytesDone,
                        plannedBytes,
                        clock.GetElapsedTime(groupMonthsStartTimestamp),
                        bytesPace,
                        groupMonthsPace);
                    ProgressMath.ReportIgnoringErrors(this.options.Progress, starting);
                    await groupMonth.Handler.ExportAsync(groupMonth, run, cancellationToken).ConfigureAwait(false);
                    bytesDone += ExportGroupMonth.EstimateBytes(groupMonth);
                    this.OnGroupMonthExported?.Invoke();
                    TimeSpan groupMonthEndElapsed = clock.GetElapsedTime(groupMonthsStartTimestamp);
                    bytesPace.Add(groupMonthEndElapsed, bytesDone);
                    groupMonthsPace.Add(groupMonthEndElapsed, groupMonthNumber);
                }

                cancellationToken.ThrowIfCancellationRequested();
                this.ThrowIfRestoreStarted();
                foreach(ExportedFile file in run.Files)
                {
                    report.FileWritten(ToManifestPath(file.RelativePath), file.SymbolDayCount, file.RowCount, file.Length);
                }

                foreach(ExportLeftOutFile file in run.LeftOutFiles)
                {
                    report.FileLeftOut(ToManifestPath(file.RelativePath), file.Reason);
                }

                // the manifest goes last: an export folder with one is complete
                journal.Add(ExportPaths.ManifestFileName);
                journal.Add(ExportPaths.ManifestHashFileName);
                report.ManifestWritten(this.WriteManifest(journal.Folder, run, startUtc, clock.GetUtcNow().UtcDateTime));
            }
            catch(Exception)
            {
                TryDeleteOwnFiles(journal, deleteFolder: timestamped);
                throw;
            }

            try
            {
                journal.CloseAndDelete();
            }
            catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException)
            {
                // the export is complete, as its manifest says; a journal left beside a manifest is passed over by later runs
            }

            report.SetElapsed(clock.GetElapsedTime(startTimestamp));
            this.options.Logger.ExportDone(this.options.CacheRoot, journal.Folder, report.FilesWritten.Count, report.RowsWritten, report.LeftOutFiles.Count, report.Elapsed);
            return report;
        }

        /// <summary>
        /// Takes <c>&lt;Directory&gt;\&lt;Label&gt;</c> for this run, its previous export set aside and deleted first, when the folder holds that
        /// export exactly as its manifest says: the manifest matches its SHA-256, every file it lists is there with its size and last write
        /// time, and nothing else is in the folder, not a file, a folder or a link. Anything off stops the run before anything is deleted.
        /// The folder is renamed to <c>&lt;Label&gt;.deleting</c> before any delete, which fails at once, changing nothing, while a file in
        /// it is held open; a run stopped while it deletes leaves that folder, with the list in its journal, for the next run to finish.
        /// </summary>
        private ExportJournal ClaimFixedFolder(LoggedRefusal refusal, string directory)
        {
            string folder = Path.Combine(directory, this.options.Label);
            string deletingFolder = folder + ".deleting";
            if(Directory.Exists(deletingFolder))
            {
                this.FinishDeleting(refusal, deletingFolder);
            }

            bool folderThere = Directory.Exists(folder);
            Directory.CreateDirectory(folder);
            bool journalThere = File.Exists(Path.Combine(folder, ExportJournal.FileName));
            ExportJournal journal;
            try
            {
                journal = ExportJournal.Open(folder, createNew: false);
            }
            catch(IOException ex)
            {
                throw new IOException(Invariant($"{folder} is being written by another export: {ex.Message}"), ex);
            }

            bool previousExportMovedAside = false;
            try
            {
                HashSet<string> stoppedRunPaths = new(journal.PreviousRunFiles, PathComparer);
                IReadOnlyList<ExportManifestFile> manifestFiles = ReadPreviousManifest(folder, out string distrustReason) ?? Array.Empty<ExportManifestFile>();
                List<string> recognized = journal.PreviousRunFiles.ToList();
                if(distrustReason == null && File.Exists(Path.Combine(folder, ExportPaths.ManifestFileName)))
                {
                    foreach(ExportManifestFile file in manifestFiles.Where(file => !stoppedRunPaths.Contains(file.RelativePath)))
                    {
                        FileInfo onDiskFile = new(ExportJournal.PathOf(folder, file.RelativePath));
                        string mismatch = !onDiskFile.Exists ? "is gone" : onDiskFile.Length != file.Length ? Invariant($"is {onDiskFile.Length:N0} bytes, not {file.Length:N0}") : onDiskFile.LastWriteTimeUtc != file.LastWriteUtc ? Invariant($"was written {onDiskFile.LastWriteTimeUtc:yyyy-MM-ddTHH:mm:ss.fffffffZ}, not {file.LastWriteUtc:yyyy-MM-ddTHH:mm:ss.fffffffZ}") : null;
                        if(mismatch != null)
                        {
                            throw refusal.Refuse(new InvalidOperationException(Invariant($"{onDiskFile.FullName}, of the previous export in {folder}, {mismatch} as its manifest says, so the export stopped with nothing deleted. Clean the folder by hand, or give another Label.")));
                        }
                    }

                    recognized.AddRange(manifestFiles.Select(file => file.RelativePath).Append(ExportPaths.ManifestFileName).Append(ExportPaths.ManifestHashFileName));
                }

                recognized = recognized.Distinct(PathComparer).ToList();
                List<string> foreign = ExportJournal.FindForeign(folder, recognized, PathComparer);
                if(foreign.Count > 0)
                {
                    string others = foreign.Count > 1 ? Invariant($", and {foreign.Count - 1} other item(s) no export wrote") : string.Empty;
                    string why = distrustReason != null ? " " + distrustReason + "." : string.Empty;
                    throw refusal.Refuse(new InvalidOperationException(Invariant($"{folder} holds {ExportJournal.PathOf(folder, foreign[0])}, which no export of this version wrote{others}.{why} An export deletes only what an export wrote, so clean the folder by hand, or give another Label.")));
                }

                if(!Directory.EnumerateFileSystemEntries(folder).Any(entry => !string.Equals(Path.GetFileName(entry), ExportJournal.FileName, StringComparison.Ordinal)))
                {
                    journal.Clear();
                    return journal;
                }

                // the list goes with the folder, so a run stopped while it deletes leaves the next one the whole of it
                journal.Clear();
                journal.AddPendingDeletes(recognized);
                journal.Dispose();
                try
                {
                    Directory.Move(folder, deletingFolder);
                }
                catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException)
                {
                    throw new IOException(Invariant($"The previous export in {folder} could not be set aside to be deleted, so nothing is deleted: {ex.Message} A file in it may be held open, by DuckDB say; close it and run again."), ex);
                }

                previousExportMovedAside = true;
                this.FinishDeleting(refusal, deletingFolder);
                Directory.CreateDirectory(folder);
                return ExportJournal.Open(folder, createNew: true);
            }
            catch
            {
                // a refused run leaves the folder as it found it; a deletion stopped part way is left to the next run
                if(!previousExportMovedAside)
                {
                    if(journalThere)
                    {
                        journal.Dispose();
                    }
                    else
                    {
                        journal.CloseAndDelete();
                    }

                    if(!folderThere)
                    {
                        TryDeleteEmptyFolder(folder);
                    }
                }

                throw;
            }
        }

        /// <summary>
        /// Deletes a previous export set aside as <c>&lt;Label&gt;.deleting</c>: the files its journal lists, then the folders they leave
        /// empty, then the folder. A folder that also holds anything else stops the run, naming it, once the export's own files are gone.
        /// </summary>
        /// <exception cref="IOException">Another run is deleting it, or a file in it cannot be deleted</exception>
        /// <exception cref="InvalidOperationException">It holds something no export wrote</exception>
        private void FinishDeleting(LoggedRefusal refusal, string deletingFolder)
        {
            using ExportJournal journal = ExportJournal.Open(deletingFolder, createNew: false);
            List<string> foreign = ExportJournal.FindForeign(deletingFolder, journal.PreviousRunFiles, PathComparer);
            try
            {
                ExportJournal.DeleteFiles(deletingFolder, journal.PreviousRunFiles);
            }
            catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException)
            {
                throw new IOException(Invariant($"The previous export, set aside in {deletingFolder}, could not all be deleted: {ex.Message} A later run finishes deleting it."), ex);
            }

            if(foreign.Count > 0)
            {
                throw refusal.Refuse(new InvalidOperationException(Invariant($"{deletingFolder}, a previous export set aside to be deleted, also holds {ExportJournal.PathOf(deletingFolder, foreign[0])}, which no export wrote; its export's files are deleted, so clean the rest by hand.")));
            }

            journal.CloseAndDelete();
            Directory.Delete(deletingFolder);
        }

        /// <summary>
        /// Deletes the incomplete exports earlier runs left in the directory: a folder named as a <see cref="OutputDirectoryMode.Timestamped"/>
        /// export is, of any label, with a journal and no manifest, whose journal no running export holds. Only the files its journal lists
        /// are deleted, then the folders they leave empty; a folder that also holds anything else, or whose journal lists a path outside it,
        /// is kept and reported.
        /// </summary>
        private void CleanIncompleteExports(string directory, CacheExportReport report)
        {
            List<string> deletedFolders = new();
            List<string> keptFolders = new();
            foreach(string folder in Directory.EnumerateDirectories(directory).Where(folder => TimestampedFolderNamePattern.IsMatch(Path.GetFileName(folder))).Order(StringComparer.Ordinal))
            {
                if(!File.Exists(Path.Combine(folder, ExportJournal.FileName)) || File.Exists(Path.Combine(folder, ExportPaths.ManifestFileName)))
                {
                    continue;
                }

                ExportJournal journal;
                try
                {
                    journal = ExportJournal.Open(folder, createNew: false);
                }
                catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException)
                {
                    // a running export holds its journal
                    continue;
                }

                string keptFor;
                try
                {
                    List<string> foreign = ExportJournal.FindForeign(folder, journal.PreviousRunFiles, PathComparer);
                    ExportJournal.DeleteFiles(folder, journal.PreviousRunFiles);
                    keptFor = foreign.Count > 0
                        ? Invariant($"it also holds {ExportJournal.PathOf(folder, foreign[0])}, which the export did not write")
                        : journal.PreviousHadBadLines ? "its journal lists a path that is no file inside it, which the export does not write" : null;
                    // its own files are gone, so the journal has done its work, and the folder is no longer an export's
                    journal.CloseAndDelete();
                    if(keptFor == null)
                    {
                        Directory.Delete(folder);
                        deletedFolders.Add(folder);
                        this.options.Logger.ExportIncompleteDeleted(folder);
                        continue;
                    }
                }
                catch(Exception ex) when(ex is not OperationCanceledException)
                {
                    keptFor = ex.Message;
                }
                finally
                {
                    journal.Dispose();
                }

                keptFolders.Add(folder);
                this.options.Logger.ExportIncompleteKept(folder, keptFor);
            }

            report.SetIncompleteExports(deletedFolders, keptFolders);
        }

        /// <summary>
        /// Refuses an export folder that would be the cache root, hold it or sit inside it, so an export never writes into the cache: the
        /// directory must not be or sit inside the root, and a <see cref="OutputDirectoryMode.Fixed"/> folder must not be or hold it
        /// </summary>
        private void ThrowIfOverlapsTheCache(LoggedRefusal refusal, string directory)
        {
            string root = Path.GetFullPath(this.options.CacheRoot);
            string folder = this.options.OutputDirectoryMode == OutputDirectoryMode.Fixed ? Path.Combine(directory, this.options.Label) : null;
            if(CacheFolders.IsInside(directory, root) || (folder != null && CacheFolders.IsInside(root, folder)))
            {
                throw refusal.Refuse(new ArgumentException(Invariant($"The export folder in {directory} must neither be, hold nor sit inside the cache root {root}; set {nameof(CacheExportOptions)}.{nameof(CacheExportOptions.ParentDirectory)} elsewhere.")));
            }
        }

        /// <summary>
        /// Writes the manifest into the export folder, under a temporary name first, so it is there whole or not at all
        /// </summary>
        /// <returns>Its size in bytes</returns>
        private long WriteManifest(string folder, ExportRun run, DateTime startUtc, DateTime endUtc)
        {
            ExportManifest manifest = new()
            {
                FormatVersion = ExportManifest.CurrentFormatVersion,
                StartedUtc = startUtc,
                EndedUtc = endUtc,
                PackageVersion = typeof(DatabentoCacheExport).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
                CacheRoot = Path.GetFullPath(this.options.CacheRoot),
                Options = new ExportManifestOptions
                {
                    Datasets = this.options.Datasets,
                    Schemas = this.options.Schemas,
                    Groups = this.options.Groups,
                    FirstDay = this.options.FirstDay,
                    LastDay = this.options.LastDay,
                    Partitioning = this.options.Partitioning.ToString(),
                    RowGroupSize = this.options.RowGroupSize,
                    Compression = this.options.Compression.ToString(),
                    CompressionLevel = this.options.CompressionLevel.ToString(),
                },
                Files = run.Files.Select(file => new ExportManifestFile
                {
                    RelativePath = ToManifestPath(file.RelativePath),
                    FirstDay = file.FirstDay,
                    LastDay = file.LastDay,
                    SymbolDayCount = file.SymbolDayCount,
                    RowCount = file.RowCount,
                    Length = file.Length,
                    LastWriteUtc = file.LastWriteUtc,
                }).ToList(),
                LeftOut = run.LeftOutFiles.Select(file => new ExportManifestLeftOut
                {
                    RelativePath = ToManifestPath(file.RelativePath),
                    Reason = file.Reason,
                }).ToList(),
            };

            string manifestPath = Path.Combine(folder, ExportPaths.ManifestFileName);
            string temporaryPath = manifestPath + ExportJournal.TemporarySuffix;
            using(FileStream manifestStream = new(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                manifestStream.Write(JsonSerializer.SerializeToUtf8Bytes(manifest, new JsonSerializerOptions { WriteIndented = true }));

                // on disk before it is published, since a manifest marks the export complete
                manifestStream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, manifestPath);

            // the manifest's hash beside it, so a manifest changed by hand is told from the one the export wrote
            string hashFileText = HashFileText(File.ReadAllBytes(manifestPath));
            string hashPath = Path.Combine(folder, ExportPaths.ManifestHashFileName);
            string temporaryHashPath = hashPath + ExportJournal.TemporarySuffix;
            using(FileStream hashFileStream = new(temporaryHashPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                hashFileStream.Write(Encoding.ASCII.GetBytes(hashFileText));
                hashFileStream.Flush(flushToDisk: true);
            }

            File.Move(temporaryHashPath, hashPath);
            return new FileInfo(manifestPath).Length + new FileInfo(hashPath).Length;
        }

        /// <summary>
        /// Stops an export once a restore of its cache starts: the files left to read may be the restored ones
        /// </summary>
        private void ThrowIfRestoreStarted()
        {
            if(CacheRestoreMarker.Exists(this.options.CacheRoot))
            {
                throw new InvalidOperationException(Invariant($"A restore of {this.options.CacheRoot} started during the export, so the export stopped; run it again once the restore is done."));
            }
        }
    }
}
