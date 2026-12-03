using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Archive.DbnPack;
using Databento.CSharpApiClient.Caching.Archive.Schemas;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.Caching.Logging;
using Databento.CSharpApiClient.DataModel;

namespace Databento.CSharpApiClient.Caching.Compaction
{
    /// <summary>
    /// Writes the next file of one archive file, by <see cref="CompactionMode"/>: a full file of the day files when there is none, else the
    /// next delta generation (the previous delta overlaid by the day files, leaving out those holding exactly what the archive serves) or a
    /// rebuild (the full file and its delta overlaid by the day files). It is checked by <see cref="ArchiveVerification"/> before it is
    /// published; only then are the files it replaces, any other file outside the current version whose days the version lists, and the
    /// absorbed day files retired. Anything that fails before publishing leaves the folder as it was.
    /// </summary>
    /// <typeparam name="TSource">Record interface</typeparam>
    /// <typeparam name="TRecord">Record type day files and archive reads give</typeparam>
    internal sealed class ArchiveGroupCompaction<TSource, TRecord>
        where TSource : class, IRecord
        where TRecord : class, TSource
    {
        private static readonly Comparer<(string Symbol, int Day)> IndexOrder = Comparer<(string Symbol, int Day)>.Create(CompareInIndexOrder);

        private readonly ArchiveSchemaHandler<TSource, TRecord> handler;

        private readonly ArchiveRecordSchema<TSource, TRecord> schema;

        private readonly ArchiveGroupRequest request;

        private readonly CompactionRun run;

        private readonly ArchiveCompactorOptions options;

        private readonly IReadOnlyList<IArchiveDayCheck> checks;

        /// <summary>
        /// Where each symbol-day of the new file comes from: its day file, or <c>null</c> for the current version's copy
        /// </summary>
        private readonly SortedDictionary<(string Symbol, int Day), FoundDayFile> sources = new(IndexOrder);

        /// <summary>
        /// The current version's files, the full file first, then its current delta; opened on every run, so one that cannot be read fails the group
        /// </summary>
        private readonly List<IArchiveFileReader<TRecord>> currentFiles = new();

        /// <summary>
        /// The day files left out of a delta because they hold exactly what the version already serves for their day; retired like the absorbed ones
        /// </summary>
        private readonly List<FoundDayFile> matchingDayFiles = new();

        /// <summary>
        /// The empty day files left out under <see cref="EmptyDayArchiving.Drop"/>; retired whether or not a file is published
        /// </summary>
        private readonly List<FoundDayFile> droppedDayFiles = new();

        /// <summary>
        /// Each check's summaries of the days the new file holds, in the order of <see cref="checks"/>
        /// </summary>
        private readonly Dictionary<(string Symbol, DateOnly Date), object>[] summaries;

        /// <summary>
        /// The symbol-days the new file holds as the current version's blocks, copied as they are
        /// </summary>
        private readonly HashSet<(string Symbol, int Day)> copiedDays = new();

        /// <summary>
        /// Whether the run writes a new full file of the current version's symbol-days rather than the next delta generation
        /// </summary>
        private bool writesRebuild;

        public ArchiveGroupCompaction(ArchiveSchemaHandler<TSource, TRecord> handler, ArchiveGroupRequest request, CompactionRun run)
        {
            this.handler = handler;
            this.schema = handler.RecordSchema;
            this.request = request;
            this.run = run;
            this.options = run.Options;
            this.checks = run.GetChecks(request.Dataset, request.Schema);
            this.summaries = this.checks.Select(_ => new Dictionary<(string Symbol, DateOnly Date), object>()).ToArray();
        }

        private bool DropsEmptyDays => this.options.EmptyDayArchiving == EmptyDayArchiving.Drop;

        /// <summary>
        /// Gets whether the new file copies the blocks of the current version's DbnPack days that are as compaction writes them today,
        /// rather than encoding them again: in every mode but <see cref="CompactionMode.Rebuild"/>, which rewrites every day with the
        /// run's settings
        /// </summary>
        private bool CopiesBlocks => this.run.ArchiveFormat == ArchiveFormat.DbnPack && this.options.CompactionMode != CompactionMode.Rebuild;

        /// <summary>
        /// Writes the next file and, unless a dry run, publishes it and retires what it replaces
        /// </summary>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <exception cref="InvalidDataException">A file of the current version cannot be read, or the new one does not match its sources; nothing was changed</exception>
        public async Task RunAsync(CancellationToken cancellationToken)
        {
            // the files the month folder's listing found: only a run holding the cache root's lock writes archive files
            string prefix = ArchiveFileName.GetSearchPrefix(this.request.Dataset, this.request.Schema, this.request.Group, this.request.Year, this.request.Month, this.run.Cutoff);
            ArchiveVersion version = ArchiveFileName.FindCurrentVersion(this.request.ArchiveFiles, prefix);
            IReadOnlyList<string> archiveFilePaths = ArchiveFileName.FindFiles(this.request.ArchiveFiles, prefix);
            if(!this.options.DryRun)
            {
                this.DeleteLeftTemporaryFiles(prefix);
            }

            PublishedFile published = null;
            try
            {
                foreach(string path in version == null ? Enumerable.Empty<string>() : version.Paths)
                {
                    this.currentFiles.Add(await ArchiveFileOpener.OpenAsync(path, this.handler.DayFileFormat, clock: this.options.Clock).ConfigureAwait(false));
                }

                this.writesRebuild = this.ChooseRebuild(version);
                this.PlanSources();
                if(version != null && !this.writesRebuild)
                {
                    await this.SetAsideMatchingDayFilesAsync(cancellationToken).ConfigureAwait(false);
                }
                else if(version != null && this.run.ArchiveFormat == ArchiveFormat.DbnPack && version.Format == ArchiveFormat.DbnPack)
                {
                    await this.LeaveOutUnreadableDayFilesAsync(cancellationToken).ConfigureAwait(false);
                }

                if(this.sources.Values.Any(dayFile => dayFile != null) || this.FoldsDelta(version) || this.Rewrites(version))
                {
                    published = await this.WriteAndPublishAsync(prefix, version, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                // the handles go before the retire deletes the files
                foreach(IArchiveFileReader<TRecord> currentFile in this.currentFiles)
                {
                    await currentFile.DisposeAsync().ConfigureAwait(false);
                }
            }

            if(!this.options.DryRun)
            {
                // the version as it stands now: a new full file alone, a new delta generation over the full file, or the version unchanged
                HashSet<string> keptPaths = new(StringComparer.OrdinalIgnoreCase);
                List<ArchiveIndex> currentVersion = new();
                if(published != null)
                {
                    keptPaths.Add(published.FilePath);
                    currentVersion.Add(published.Index);
                }

                if(version != null && published == null)
                {
                    keptPaths.UnionWith(version.Paths);
                    currentVersion.AddRange(this.currentFiles.Select(currentFile => currentFile.Index));
                }
                else if(version != null && !this.writesRebuild)
                {
                    keptPaths.Add(version.FullFilePath);
                    currentVersion.Add(this.currentFiles[0].Index);
                }

                // the indexes of the files the run opened, the files a new one replaces among them, so those are not opened again
                Dictionary<string, ArchiveIndex> openedIndexes = new(StringComparer.OrdinalIgnoreCase);
                for(int i = 0; i < this.currentFiles.Count; ++i)
                {
                    openedIndexes[version.Paths[i]] = this.currentFiles[i].Index;
                }

                IEnumerable<FoundDayFile> absorbed = published != null ? this.sources.Values.Where(dayFile => dayFile != null) : Enumerable.Empty<FoundDayFile>();
                await this.RetireAsync(archiveFilePaths.Where(path => !keptPaths.Contains(path)).ToList(), currentVersion, openedIndexes, absorbed.Concat(this.matchingDayFiles).Concat(this.droppedDayFiles).ToList(), cancellationToken).ConfigureAwait(false);
            }
        }

        private static int CompareInIndexOrder((string Symbol, int Day) first, (string Symbol, int Day) second)
        {
            int bySymbol = string.CompareOrdinal(first.Symbol, second.Symbol);
            return bySymbol != 0 ? bySymbol : first.Day.CompareTo(second.Day);
        }

        /// <summary>
        /// Deletes the temporary files a killed run left; only one run writes a folder at a time, so none is still being written
        /// </summary>
        private void DeleteLeftTemporaryFiles(string prefix)
        {
            foreach(string path in this.request.ArchiveFiles.Where(path => ArchiveFileName.IsTemporaryFileOf(Path.GetFileName(path), prefix)))
            {
                if(ArchiveFileOperations.TryDeleteOnce(path))
                {
                    this.options.Logger.TemporaryFileDeleted(path);
                }
            }
        }

        /// <summary>
        /// A new full file's build time: now, or a second after the newest build any file in the folder carries if that is not in the past,
        /// since only the newest full file is read and a left delta must never pass for one of the new full file
        /// </summary>
        private DateTime GetBuildTime(DateTime? latestBuildUtc)
        {
            DateTime now = this.options.Clock.GetUtcNow().UtcDateTime;
            DateTime builtUtc = new(now.Ticks - (now.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc);
            if(latestBuildUtc.HasValue && builtUtc <= latestBuildUtc.Value)
            {
                builtUtc = latestBuildUtc.Value.AddSeconds(1);
            }

            return builtUtc;
        }

        /// <summary>
        /// Writes the new file under a temporary name, checks it and publishes it
        /// </summary>
        /// <returns>The published file, or <c>null</c> when no day file could be read or kept, so there was nothing to publish</returns>
        private async Task<PublishedFile> WriteAndPublishAsync(string prefix, ArchiveVersion version, CancellationToken cancellationToken)
        {
            ArchiveFileIdentity identity = version == null || this.writesRebuild
                ? new ArchiveFileIdentity(this.request.Dataset, this.request.Schema, this.request.Group, this.request.Year, this.request.Month, this.run.Cutoff, this.GetBuildTime(ArchiveFileName.FindLatestBuildTime(this.request.ArchiveFiles, prefix)), 0, this.run.ArchiveFormat)
                : new ArchiveFileIdentity(this.request.Dataset, this.request.Schema, this.request.Group, this.request.Year, this.request.Month, this.run.Cutoff, version.BuiltUtc, version.DeltaGeneration + 1, version.Format);
            string outputDirectory = this.options.DryRun ? Path.Combine(this.options.DryRunFolder, this.request.RelativeDirectory) : this.request.DirectoryPath;
            Directory.CreateDirectory(outputDirectory);
            string publishedPath = Path.Combine(outputDirectory, identity.FileName);
            string temporaryPath = Path.Combine(outputDirectory, ArchiveFileName.GetTemporaryFileName(identity.FileName));

            ArchiveIndex index;
            int dayFilesAbsorbed;
            List<SuspectDayFile> suspects;
            try
            {
                index = await this.WriteAsync(temporaryPath, identity, cancellationToken).ConfigureAwait(false);
                this.options.Logger.ArchiveFileWritten(temporaryPath, this.options.Verification);
                this.run.OnTemporaryFileWritten?.Invoke(temporaryPath);
                await this.VerifyAsync(temporaryPath, index, cancellationToken).ConfigureAwait(false);

                if(this.options.Verification != ArchiveVerification.None)
                {
                    this.options.Logger.ArchiveFileVerified(temporaryPath, this.options.Verification);
                }

                dayFilesAbsorbed = this.sources.Values.Count(dayFile => dayFile != null);
                if(dayFilesAbsorbed == 0 && !this.FoldsDelta(version) && !this.Rewrites(version))
                {
                    // every day file was unreadable or dropped, so the new file would add nothing to the current version
                    this.options.Logger.NothingToPublish(this.request.RelativeDirectory, this.request.Group);
                    return null;
                }

                suspects = this.FindSuspects(index);

                // a dry run's folder is never read, so its file is named as a real one would be, for a query to find
                File.Move(temporaryPath, publishedPath, overwrite: this.options.DryRun);
            }
            finally
            {
                ArchiveFileOperations.TryDeleteOnce(temporaryPath);
            }

            // reported once the days are published, so a group that fails lists none of them
            foreach(SuspectDayFile suspect in suspects)
            {
                this.run.Report.DayFileSuspect(suspect);
            }

            this.options.Logger.SuspectDaysFound(this.request.RelativeDirectory, this.request.Group, suspects);

            // the files the new one replaces: the whole version for a rebuild, the previous generation for a delta
            IEnumerable<string> replaced = version == null ? Enumerable.Empty<string>() : this.writesRebuild ? version.Paths : version.Paths.Skip(1);
            long bytesBefore = this.sources.Values.Where(dayFile => dayFile != null).Sum(dayFile => dayFile.Length) + replaced.Sum(path => new FileInfo(path).Length);
            bool deltaFolded = this.writesRebuild && this.currentFiles.Count > 1;
            this.run.Report.GroupWritten(identity.Kind, dayFilesAbsorbed, deltaFolded, index.Entries.Count, index.RowCount, bytesBefore, new FileInfo(publishedPath).Length);
            this.options.Logger.ArchiveFilePublished(publishedPath, index.Entries.Count, dayFilesAbsorbed, deltaFolded);
            return new PublishedFile(publishedPath, index);
        }

        /// <summary>
        /// Runs the checks on the new file's day-file days, each against every day the group-month serves once the file is published. The
        /// suspect days are archived all the same: downloading one again saves a day file that is read ahead of the archive.
        /// </summary>
        /// <returns>The day files the suspect days came from, each once</returns>
        private List<SuspectDayFile> FindSuspects(ArchiveIndex index)
        {
            List<SuspectDayFile> found = new();
            if(this.checks.Count == 0)
            {
                return found;
            }

            // a new delta generation is served over the full file, in place of the previous one; a new full file alone
            Dictionary<(string Symbol, int Day), ArchiveIndexEntry> served = new();
            foreach(ArchiveIndexEntry entry in (this.writesRebuild ? Enumerable.Empty<IArchiveFileReader<TRecord>>() : this.currentFiles.Take(1)).SelectMany(file => file.Index.Entries).Concat(index.Entries))
            {
                served[(entry.Symbol, entry.Day)] = entry;
            }

            List<ArchiveDay> servedDays = served.Values.Select(this.ToArchiveDay).ToList();
            List<ArchiveDay> dayFileDays = index.Entries.Where(entry => this.sources[(entry.Symbol, entry.Day)] != null).Select(this.ToArchiveDay).ToList();
            HashSet<(string Symbol, int Day)> reported = new();
            for(int i = 0; i < this.checks.Count; ++i)
            {
                ArchiveGroupDays days = new(this.request.Dataset, this.request.Schema, this.request.Group, this.request.Year, this.request.Month, servedDays, dayFileDays, this.summaries[i]);
                foreach(ArchiveDaySuspect suspect in this.checks[i].FindSuspects(days) ?? Enumerable.Empty<ArchiveDaySuspect>())
                {
                    if(suspect == null || suspect.Day.Date.Year != this.request.Year || suspect.Day.Date.Month != this.request.Month)
                    {
                        continue;
                    }

                    (string Symbol, int Day) key = (suspect.Day.Symbol, suspect.Day.Date.Day);
                    if(!this.sources.TryGetValue(key, out FoundDayFile dayFile) || dayFile == null || !reported.Add(key))
                    {
                        // not a day-file day, or found by an earlier check
                        continue;
                    }

                    found.Add(new SuspectDayFile(this.ToRelativePath(dayFile), suspect, dayFile.LastWriteUtc));
                }
            }

            return found;
        }

        private ArchiveDay ToArchiveDay(ArchiveIndexEntry entry)
        {
            return new ArchiveDay(entry.Symbol, new DateOnly(this.request.Year, this.request.Month, entry.Day), entry.RecordCount);
        }

        private string ToRelativePath(FoundDayFile dayFile)
        {
            return this.ToRelativePath(dayFile.FilePath);
        }

        private string ToRelativePath(string path)
        {
            return Path.GetRelativePath(this.options.CacheRoot, path);
        }

        /// <summary>
        /// Decides between a rebuild and the next delta generation, as <see cref="CompactionWork.ChoosesRebuild"/> does
        /// </summary>
        /// <returns><c>false</c> when there is no full file, so the run writes one of the day files</returns>
        private bool ChooseRebuild(ArchiveVersion version)
        {
            return CompactionWork.ChoosesRebuild(version, this.run);
        }

        /// <summary>
        /// Gets whether the run rewrites the version with the run's settings even with no day file to add, as
        /// <see cref="CompactionWork.Rewrites"/> does
        /// </summary>
        private bool Rewrites(ArchiveVersion version)
        {
            return CompactionWork.Rewrites(version, this.run);
        }

        /// <summary>
        /// Gets whether the run folds a delta into a new full file even with no day file to add, as <see cref="CompactionWork.FoldsDelta"/> does
        /// </summary>
        private bool FoldsDelta(ArchiveVersion version)
        {
            return CompactionWork.FoldsDelta(version, this.writesRebuild, this.run);
        }

        /// <summary>
        /// Plans the new file's symbol-days: a rebuild's are the full file's and its delta's, the next delta generation's the previous delta's,
        /// each overlaid by the day files
        /// </summary>
        private void PlanSources()
        {
            foreach(IArchiveFileReader<TRecord> currentFile in this.writesRebuild ? this.currentFiles : this.currentFiles.Skip(1))
            {
                foreach(ArchiveIndexEntry entry in currentFile.Index.Entries)
                {
                    this.sources[(entry.Symbol, entry.Day)] = null;
                }
            }

            foreach(FoundDayFile dayFile in this.request.DayFiles)
            {
                this.sources[(dayFile.RawSymbol, dayFile.Date.Day)] = dayFile;
            }
        }

        /// <summary>
        /// Finds the current version's file the new file copies a symbol-day from: for a rebuild the delta when it lists the day, else the
        /// full file; for the next delta generation the previous delta alone
        /// </summary>
        /// <returns>The file, or <c>null</c> when none of those lists the day</returns>
        private IArchiveFileReader<TRecord> FindCurrentCopy((string Symbol, int Day) symbolDay)
        {
            if(this.writesRebuild)
            {
                return this.FindServedCopy(symbolDay);
            }

            return this.currentFiles.Count > 1 && this.currentFiles[1].Index.TryLocate(symbolDay.Symbol, symbolDay.Day, out _) ? this.currentFiles[1] : null;
        }

        /// <summary>
        /// Finds the current version's file the archive serves a symbol-day from: the delta when it lists the day, else the full file
        /// </summary>
        /// <returns>The file, or <c>null</c> when none lists the day</returns>
        private IArchiveFileReader<TRecord> FindServedCopy((string Symbol, int Day) symbolDay)
        {
            for(int i = this.currentFiles.Count - 1; i >= 0; --i)
            {
                if(this.currentFiles[i].Index.TryLocate(symbolDay.Symbol, symbolDay.Day, out _))
                {
                    return this.currentFiles[i];
                }
            }

            return null;
        }

        /// <summary>
        /// Takes out of a delta's sources the day files holding exactly, record by record, what the version serves for their day (the delta's
        /// copy, else the full file's), e.g. a download again that brought back the same data; they are retired without another copy, and a
        /// day the previous delta holds keeps its copy. One that cannot be read or holds a record that cannot be written stays, for the
        /// write to report, and so does an empty one under <see cref="EmptyDayArchiving.Drop"/>, for the write to drop.
        /// </summary>
        private async Task SetAsideMatchingDayFilesAsync(CancellationToken cancellationToken)
        {
            foreach(KeyValuePair<(string Symbol, int Day), FoundDayFile> source in this.sources.Where(planned => planned.Value != null).ToList())
            {
                cancellationToken.ThrowIfCancellationRequested();

                IArchiveFileReader<TRecord> served = this.FindServedCopy(source.Key);
                if(served == null)
                {
                    continue;
                }

                TRecord[] dayFileRecords;
                try
                {
                    dayFileRecords = await DayFile.ReadAsync(source.Value.FilePath, this.handler.DayFileFormat, cancellationToken, this.options.Clock).ConfigureAwait(false);
                }
                catch(Exception ex) when(IsUnreadable(ex))
                {
                    continue;
                }

                if((dayFileRecords.Length == 0 && this.DropsEmptyDays) || dayFileRecords.Any(record => record != null && this.schema.FindUnwritableValue(record) != null))
                {
                    // comparing an unwritable record could throw, as reading its value does
                    continue;
                }

                TRecord[] servedRecords = await served.ReadSymbolDayAsync(source.Key.Symbol, new DateTime(this.request.Year, this.request.Month, source.Key.Day)).ConfigureAwait(false);
                if(this.HoldSameRecords(dayFileRecords, servedRecords))
                {
                    if(this.FindCurrentCopy(source.Key) != null)
                    {
                        this.sources[source.Key] = null;
                    }
                    else
                    {
                        this.sources.Remove(source.Key);
                    }

                    this.matchingDayFiles.Add(source.Value);
                    this.run.Report.DayFileMatchingArchive();
                }
            }
        }

        /// <summary>
        /// Takes the day files that cannot be read out of a DbnPack rebuild before it starts, reporting each, so a group whose only new day
        /// files are unreadable is not rewritten whole on every run to publish nothing; each day keeps the copy the version has
        /// </summary>
        private async Task LeaveOutUnreadableDayFilesAsync(CancellationToken cancellationToken)
        {
            foreach(KeyValuePair<(string Symbol, int Day), FoundDayFile> source in this.sources.Where(planned => planned.Value != null).ToList())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if(await this.TryReadDayFileAsync(source.Value, cancellationToken).ConfigureAwait(false) != null)
                {
                    continue;
                }

                if(this.FindCurrentCopy(source.Key) != null)
                {
                    this.sources[source.Key] = null;
                }
                else
                {
                    this.sources.Remove(source.Key);
                }
            }
        }

        private static bool IsUnreadable(Exception ex)
        {
            return ex is InvalidDataException || ex is JsonException || ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException;
        }

        private bool HoldSameRecords(TRecord[] dayFileRecords, TRecord[] servedRecords)
        {
            if(servedRecords == null || dayFileRecords.Length != servedRecords.Length || dayFileRecords.Any(record => record == null))
            {
                return false;
            }

            for(int i = 0; i < dayFileRecords.Length; ++i)
            {
                if(this.schema.FindDifferentColumn(dayFileRecords[i], servedRecords[i]) != null)
                {
                    return false;
                }
            }

            return true;
        }

        private async Task<ArchiveIndex> WriteAsync(string temporaryPath, ArchiveFileIdentity identity, CancellationToken cancellationToken)
        {
            FileStream archiveFileStream = new(temporaryPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            await using(archiveFileStream.ConfigureAwait(false))
            {
                ArchiveIndex index = identity.Format == ArchiveFormat.DbnPack
                    ? await DbnPackArchive.WriteAsync(archiveFileStream, this.handler.DayFileFormat, identity, this.options.DbnBlockOrder, this.LoadSymbolDaysAsync(cancellationToken), cancellationToken).ConfigureAwait(false)
                    : await ArchiveFile.WriteInOrderAsync(archiveFileStream, this.schema, identity, ToRecordsAsync(this.LoadSymbolDaysAsync(cancellationToken), cancellationToken)).ConfigureAwait(false);

                // on disk before it is published and anything it replaces is deleted, not only in the cache a power loss would empty
                archiveFileStream.Flush(flushToDisk: true);
                return index;
            }
        }

        /// <summary>
        /// Loads the new file's symbol-days one at a time, in the order the file holds them (index order, or a DbnPack file's block order),
        /// and has the checks summarize each. A day file that cannot be read
        /// or written is left on disk and out of the new file, which keeps the copy it would have replaced: the previous delta's for a delta,
        /// the version's for a rebuild, if any. Under <see cref="EmptyDayArchiving.Drop"/> an empty day file is left out the same way, and
        /// deleted, and an empty copy is left out of the new file. A copy whose DbnPack blocks are as compaction writes them today is
        /// copied as those blocks, while <see cref="CopiesBlocks"/>; it is decoded only for the checks, if any.
        /// </summary>
        private async IAsyncEnumerable<DbnPackArchiveDay<TSource>> LoadSymbolDaysAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach(KeyValuePair<(string Symbol, int Day), FoundDayFile> source in this.InWriteOrder())
            {
                cancellationToken.ThrowIfCancellationRequested();

                DateTime date = new(this.request.Year, this.request.Month, source.Key.Day);
                if(source.Value != null)
                {
                    ArchiveSymbolDay<TSource> dayFileDay = await this.TryReadDayFileAsync(source.Value, cancellationToken).ConfigureAwait(false);
                    if(dayFileDay != null && dayFileDay.Records.Length == 0 && this.DropsEmptyDays)
                    {
                        // dropped like an unreadable one: the day keeps the copy it would have replaced, if any
                        this.droppedDayFiles.Add(source.Value);
                        this.run.Report.EmptyDayFileDropped();
                    }
                    else if(dayFileDay != null)
                    {
                        this.Summarize(dayFileDay);
                        yield return DbnPackArchiveDay<TSource>.Encoded(dayFileDay);
                        continue;
                    }

                    if(this.FindCurrentCopy(source.Key) == null)
                    {
                        this.sources.Remove(source.Key);
                        continue;
                    }

                    this.sources[source.Key] = null;
                }

                IArchiveFileReader<TRecord> currentCopy = this.FindCurrentCopy(source.Key);
                DbnPackArchiveDay<TSource> copiedBlocksDay = this.CopiesBlocks && currentCopy is DbnPackArchiveReader<TSource, TRecord> dbnPackCopy
                    ? await dbnPackCopy.ReadBlocksToCopyAsync(source.Key.Symbol, date, cancellationToken).ConfigureAwait(false)
                    : null;
                if(copiedBlocksDay != null)
                {
                    if(copiedBlocksDay.RecordCount == 0 && this.DropsEmptyDays)
                    {
                        this.sources.Remove(source.Key);
                        continue;
                    }

                    if(this.checks.Count > 0)
                    {
                        this.Summarize(new ArchiveSymbolDay<TSource>(source.Key.Symbol, date, await currentCopy.ReadSymbolDayAsync(source.Key.Symbol, date).ConfigureAwait(false)));
                    }

                    this.copiedDays.Add(source.Key);
                    yield return copiedBlocksDay;
                    continue;
                }

                TRecord[] copiedRecords = await currentCopy.ReadSymbolDayAsync(source.Key.Symbol, date).ConfigureAwait(false);
                if(copiedRecords.Length == 0 && this.DropsEmptyDays)
                {
                    this.sources.Remove(source.Key);
                    continue;
                }

                ArchiveSymbolDay<TSource> copiedDay = new(source.Key.Symbol, date, copiedRecords);
                this.Summarize(copiedDay);
                yield return DbnPackArchiveDay<TSource>.Encoded(copiedDay);
            }
        }

        /// <summary>
        /// Gives a Parquet file the records of the symbol-days, none of which is ever copied as blocks
        /// </summary>
        private static async IAsyncEnumerable<ArchiveSymbolDay<TSource>> ToRecordsAsync(IAsyncEnumerable<DbnPackArchiveDay<TSource>> symbolDays, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach(DbnPackArchiveDay<TSource> symbolDay in symbolDays.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                yield return symbolDay.EncodedDay ?? throw new InvalidOperationException(Invariant($"{symbolDay.Symbol} {symbolDay.Date:yyyy-MM-dd} came as DbnPack blocks for a Parquet file."));
            }
        }

        /// <summary>
        /// Lists the sources in the order the new file holds them: index order, by symbol then day, but by day then symbol for a DbnPack file
        /// of that block order
        /// </summary>
        private List<KeyValuePair<(string Symbol, int Day), FoundDayFile>> InWriteOrder()
        {
            List<KeyValuePair<(string Symbol, int Day), FoundDayFile>> sourcesInWriteOrder = this.sources.ToList();
            if(this.run.ArchiveFormat == ArchiveFormat.DbnPack && this.options.DbnBlockOrder == DbnBlockOrder.ByDayThenSymbol)
            {
                sourcesInWriteOrder = sourcesInWriteOrder.OrderBy(source => source.Key.Day).ThenBy(source => source.Key.Symbol, StringComparer.Ordinal).ToList();
            }

            return sourcesInWriteOrder;
        }

        private void Summarize(ArchiveSymbolDay<TSource> symbolDay)
        {
            if(this.checks.Count == 0)
            {
                return;
            }

            // the records go on to be written, so a check gets them read-only
            ArchiveDay day = new(symbolDay.Symbol, DateOnly.FromDateTime(symbolDay.Date), symbolDay.Records.Length);
            IReadOnlyList<IRecord> records = Array.AsReadOnly(symbolDay.Records);
            for(int i = 0; i < this.checks.Count; ++i)
            {
                object summary = this.checks[i].Summarize(day, records);
                if(summary != null)
                {
                    this.summaries[i][(day.Symbol, day.Date)] = summary;
                }
            }
        }

        private async Task<ArchiveSymbolDay<TSource>> TryReadDayFileAsync(FoundDayFile dayFile, CancellationToken cancellationToken)
        {
            try
            {
                TRecord[] records = await DayFile.ReadAsync(dayFile.FilePath, this.handler.DayFileFormat, cancellationToken, this.options.Clock).ConfigureAwait(false);
                foreach(TRecord record in records)
                {
                    string problem = this.schema.FindUnwritableValue(record);
                    if(problem != null)
                    {
                        throw new InvalidDataException(problem);
                    }
                }

                // refuses records of another symbol
                return new ArchiveSymbolDay<TSource>(dayFile.RawSymbol, dayFile.Date, records);
            }
            catch(IOException ex) when(HeldFileRetry.IsSharingViolation(ex))
            {
                // whole, only held by another handle for now: left out and on disk for the next run, not reported unreadable
                this.options.Logger.DayFileLeftOut(dayFile.FilePath, ex.Message);
                return null;
            }
            catch(Exception ex) when(IsUnreadable(ex))
            {
                this.options.Logger.DayFileLeftOut(dayFile.FilePath, ex.Message);
                this.run.Report.DayFileUnreadable(this.ToRelativePath(dayFile), ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Checks the new file by <see cref="ArchiveCompactorOptions.Verification"/>: its index read back against the index written and the
        /// symbol-days merged, and for <see cref="ArchiveVerification.EveryRecord"/> and <see cref="ArchiveVerification.RecordsOrBlocks"/>
        /// each symbol-day record by record, column by column, against its source read again. A day copied as its blocks has its blocks
        /// compared with its source's (<see cref="VerifyCopiedBlocksAsync"/>), then, for <see cref="ArchiveVerification.RecordsOrBlocks"/>,
        /// is decoded once and its records counted instead.
        /// </summary>
        private async Task VerifyAsync(string temporaryPath, ArchiveIndex index, CancellationToken cancellationToken)
        {
            if(this.options.Verification == ArchiveVerification.None)
            {
                return;
            }

            // read back as the client reads it; the temporary name names no format, so the format is the written index's
            if(index.Identity.Format == ArchiveFormat.DbnPack)
            {
                IArchiveFileReader<TRecord> written = await DbnPackArchiveReader<TSource, TRecord>.OpenAsync(temporaryPath, this.handler.DayFileFormat, CachedDatabentoClientOptions.DefaultMaxSliceDecodesPerRead).ConfigureAwait(false);
                await using(written.ConfigureAwait(false))
                {
                    await this.VerifyAsync(written, index, cancellationToken).ConfigureAwait(false);
                }

                return;
            }

            FileStream archiveFileStream = new(temporaryPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            await using(archiveFileStream.ConfigureAwait(false))
            {
                IArchiveFileReader<TRecord> written = await ArchiveFile.OpenAsync(archiveFileStream, this.schema).ConfigureAwait(false);
                await using(written.ConfigureAwait(false))
                {
                    await this.VerifyAsync(written, index, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Checks a new file read back, as <see cref="VerifyAsync(string, ArchiveIndex, CancellationToken)"/> says
        /// </summary>
        private async Task VerifyAsync(IArchiveFileReader<TRecord> written, ArchiveIndex index, CancellationToken cancellationToken)
        {
            if(!string.Equals(written.Index.ToJson(), index.ToJson(), StringComparison.Ordinal))
            {
                throw new InvalidDataException("The index read back is not the index written.");
            }

            if(!written.Index.Entries.Select(entry => (entry.Symbol, entry.Day)).SequenceEqual(this.sources.Keys))
            {
                throw new InvalidDataException("The file does not hold exactly the symbol-days merged.");
            }

            if(this.options.Verification == ArchiveVerification.CountsOnly)
            {
                return;
            }

            foreach(ArchiveIndexEntry entry in written.Index.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                DateTime date = new(this.request.Year, this.request.Month, entry.Day);
                if(this.copiedDays.Contains((entry.Symbol, entry.Day)))
                {
                    await this.VerifyCopiedBlocksAsync(written, entry, date, cancellationToken).ConfigureAwait(false);
                    if(this.options.Verification == ArchiveVerification.RecordsOrBlocks)
                    {
                        // the same bytes as its source's decode to the same records, so decoded once, and counted
                        TRecord[] records = await written.ReadSymbolDayAsync(entry.Symbol, date).ConfigureAwait(false);
                        if(records == null || records.Length != entry.RecordCount)
                        {
                            throw new InvalidDataException(Invariant($"{entry.Symbol} {date:yyyy-MM-dd} reads back {records?.Length} records, its index {entry.RecordCount}."));
                        }

                        continue;
                    }
                }

                FoundDayFile dayFile = this.sources[(entry.Symbol, entry.Day)];
                TSource[] expected = dayFile != null
                    ? await DayFile.ReadAsync(dayFile.FilePath, this.handler.DayFileFormat, cancellationToken, this.options.Clock).ConfigureAwait(false)
                    : await this.FindCurrentCopy((entry.Symbol, entry.Day)).ReadSymbolDayAsync(entry.Symbol, date).ConfigureAwait(false);
                TRecord[] actual = await written.ReadSymbolDayAsync(entry.Symbol, date).ConfigureAwait(false);
                if(expected == null || actual == null || expected.Length != actual.Length)
                {
                    throw new InvalidDataException(Invariant($"{entry.Symbol} {date:yyyy-MM-dd} reads back {actual?.Length} records, its source holds {expected?.Length}."));
                }

                for(int i = 0; i < expected.Length; ++i)
                {
                    string column = this.schema.FindDifferentColumn(expected[i], actual[i]);
                    if(column != null)
                    {
                        throw new InvalidDataException(Invariant($"{entry.Symbol} {date:yyyy-MM-dd} record {i} reads back a different {column} than its source."));
                    }
                }
            }
        }

        /// <summary>
        /// Checks a day the new file copied as its blocks: each block, with its slice number, record count and flag, the same as in the file
        /// it was copied from
        /// </summary>
        private async Task VerifyCopiedBlocksAsync(IArchiveFileReader<TRecord> written, ArchiveIndexEntry entry, DateTime date, CancellationToken cancellationToken)
        {
            DbnPackDay source = await ((DbnPackArchiveReader<TSource, TRecord>)this.FindCurrentCopy((entry.Symbol, entry.Day))).ReadDayBlocksAsync(entry.Symbol, date, cancellationToken).ConfigureAwait(false);
            DbnPackDay copy = await ((DbnPackArchiveReader<TSource, TRecord>)written).ReadDayBlocksAsync(entry.Symbol, date, cancellationToken).ConfigureAwait(false);
            if(source == null || copy == null || !copy.HeaderBlock.Span.SequenceEqual(source.HeaderBlock.Span) || copy.Slices.Count != source.Slices.Count
                || copy.Slices.Where((slice, i) => !IsSameSlice(slice, source.Slices[i])).Any())
            {
                throw new InvalidDataException(Invariant($"{entry.Symbol} {date:yyyy-MM-dd} does not hold the blocks it was copied from."));
            }
        }

        private static bool IsSameSlice(DbnPackSlice copy, DbnPackSlice source)
        {
            return copy.SliceNumber == source.SliceNumber && copy.RecordCount == source.RecordCount && copy.HoldsEarlierRecords == source.HoldsEarlierRecords && copy.Block.Span.SequenceEqual(source.Block.Span);
        }

        /// <summary>
        /// Retires the files outside the current version whose days it lists (the files the published one replaces, and what a killed run
        /// left) and the day files the version now holds (absorbed, or matching what it served) or that were dropped, with the legacy day
        /// files they superseded, each day file only while still as the run found it. The published file was checked; until a backup holds it, it is the only copy of the absorbed
        /// day files, as they were before the run.
        /// </summary>
        /// <param name="outsideFiles">The full files and deltas outside the version as it stands after the run</param>
        /// <param name="currentVersion">The indexes of the version's files as it stands after the run</param>
        /// <param name="openedIndexes">The indexes of the files the run opened, by path</param>
        /// <param name="dayFiles">The day files to retire</param>
        /// <param name="cancellationToken">Cancellation token</param>
        private async Task RetireAsync(IReadOnlyList<string> outsideFiles, IReadOnlyList<ArchiveIndex> currentVersion, IReadOnlyDictionary<string, ArchiveIndex> openedIndexes, IReadOnlyList<FoundDayFile> dayFiles, CancellationToken cancellationToken)
        {
            foreach(string path in outsideFiles)
            {
                if(!await this.IsListedByVersionAsync(path, currentVersion, openedIndexes).ConfigureAwait(false))
                {
                    // it may hold a day's only copy, such as a delta whose full file is gone
                    this.options.Logger.FileOrphaned(path);
                    this.run.Report.FileOrphaned(this.ToRelativePath(path));
                    continue;
                }

                if(await this.run.FileOperations.DeleteAsync(path, null, cancellationToken).ConfigureAwait(false) != DeleteResult.Deleted)
                {
                    this.run.Report.FileLeft(this.ToRelativePath(path));
                }
            }

            foreach(FoundDayFile dayFile in dayFiles.SelectMany(dayFile => dayFile.Superseded == null ? new[] { dayFile } : new[] { dayFile, dayFile.Superseded }))
            {
                // checked before every attempt: a day downloaded again during a retry's wait is the next run's to absorb
                switch(await this.run.FileOperations.DeleteAsync(dayFile.FilePath, () => IsAsFound(dayFile), cancellationToken).ConfigureAwait(false))
                {
                    case DeleteResult.Deleted:
                        this.run.Report.DayFileDeleted();
                        break;
                    case DeleteResult.Changed:
                        this.options.Logger.DayFileChangedDuringRun(dayFile.FilePath);
                        this.run.Report.DayFileChangedDuringRun();
                        break;
                    default:
                        this.run.Report.FileLeft(this.ToRelativePath(dayFile));
                        break;
                }
            }

            if(this.options.DeleteEmptyDayDirectories)
            {
                foreach(string directory in dayFiles.Select(dayFile => Path.GetDirectoryName(dayFile.FilePath)).Distinct(StringComparer.OrdinalIgnoreCase).Where(directory => !string.Equals(directory, this.request.DirectoryPath, StringComparison.OrdinalIgnoreCase)))
                {
                    TryDeleteEmptyDirectory(directory);
                }
            }
        }

        /// <summary>
        /// Deletes a day folder the run emptied, unless it holds anything: a day file a client saved just now, or one of another group,
        /// keeps it. A client finding it gone creates it again.
        /// </summary>
        private static void TryDeleteEmptyDirectory(string directory)
        {
            try
            {
                Directory.Delete(directory, recursive: false);
            }
            catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException)
            {
                // not empty, gone already, or in use: left for the next run
            }
        }

        /// <summary>
        /// Gets whether a day file is still there as the run found it: of the size and last write time it had
        /// </summary>
        private static bool IsAsFound(FoundDayFile dayFile)
        {
            FileInfo currentDayFile = new(dayFile.FilePath);
            return currentDayFile.Exists && currentDayFile.Length == dayFile.Length && currentDayFile.LastWriteTimeUtc == dayFile.LastWriteUtc;
        }

        /// <summary>
        /// Gets whether the current version lists every symbol-day a file outside it lists with records, so deleting the file loses no
        /// data. The files a rebuild or a delta replaces do by construction. A file that cannot be opened does not.
        /// </summary>
        private async Task<bool> IsListedByVersionAsync(string path, IReadOnlyList<ArchiveIndex> currentVersion, IReadOnlyDictionary<string, ArchiveIndex> openedIndexes)
        {
            if(!openedIndexes.TryGetValue(path, out ArchiveIndex index))
            {
                try
                {
                    IArchiveFileReader<TRecord> reader = await ArchiveFileOpener.OpenAsync(path, this.handler.DayFileFormat, clock: this.options.Clock).ConfigureAwait(false);
                    await using(reader.ConfigureAwait(false))
                    {
                        index = reader.Index;
                    }
                }
                catch(Exception ex) when(ex is InvalidDataException || ex is IOException || ex is UnauthorizedAccessException)
                {
                    return false;
                }
            }

            return index.Entries
                .Where(entry => entry.RecordCount > 0)
                .All(entry => currentVersion.Any(currentFile => currentFile.TryLocate(entry.Symbol, entry.Day, out _)));
        }

        /// <summary>
        /// A file the run published, and the index it was written with
        /// </summary>
        private sealed record PublishedFile(string FilePath, ArchiveIndex Index);
    }
}
