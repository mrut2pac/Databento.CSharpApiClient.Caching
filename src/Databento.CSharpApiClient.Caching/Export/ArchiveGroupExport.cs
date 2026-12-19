using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.Caching.Common;
using Databento.CSharpApiClient.DataModel;

namespace Databento.CSharpApiClient.Caching.Export
{
    /// <summary>
    /// Exports one group-month of the snapshot to its partition files: each symbol-day as the cached client serves it, its day file if it has one, else its archive version's copy,
    /// the delta's over the full file's. An order-book day is read and written a slice at a time, from its <c>.dbnday</c> file or a DbnPack version alike, so no day is held whole.
    /// A file whose sources are not all as listed is left out whole, and the cache is never changed.
    /// </summary>
    /// <typeparam name="TSource">Record interface</typeparam>
    /// <typeparam name="TRecord">Record type day files and archive reads give</typeparam>
    internal sealed class ArchiveGroupExport<TSource, TRecord>
        where TSource : class, IRecord
        where TRecord : class, TSource
    {
        private readonly ArchiveSchemaHandler<TSource, TRecord> handler;

        private readonly ExportGroupMonth groupMonth;

        private readonly ExportRun run;

        private readonly List<IArchiveFileReader<TRecord>> versionFiles = new();

        public ArchiveGroupExport(ArchiveSchemaHandler<TSource, TRecord> handler, ExportGroupMonth groupMonth, ExportRun run)
        {
            this.handler = handler;
            this.groupMonth = groupMonth;
            this.run = run;
        }

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            try
            {
                string problem = await this.OpenVersionAsync().ConfigureAwait(false);
                if(problem != null)
                {
                    this.run.AddLeftOutFile(this.GroupMonthPath(), problem);
                    return;
                }

                this.run.OnVersionOpened?.Invoke();
                SortedDictionary<SymbolDayKey, FoundDayFile> sources = this.PlanSources();
                if(this.run.Partitioning == ExportPartitioning.Month)
                {
                    if(sources.Count > 0)
                    {
                        await this.WriteFileAsync(this.FileOf(this.groupMonth.FirstDay), sources.ToList(), cancellationToken).ConfigureAwait(false);
                    }

                    return;
                }

                foreach(IGrouping<int, KeyValuePair<SymbolDayKey, FoundDayFile>> day in sources.GroupBy(source => source.Key.Day).OrderBy(day => day.Key))
                {
                    await this.WriteFileAsync(this.FileOf(new DateOnly(this.groupMonth.Year, this.groupMonth.Month, day.Key)), day.ToList(), cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                foreach(IArchiveFileReader<TRecord> versionFile in this.versionFiles)
                {
                    await versionFile.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Opens the version's files, full file then delta, each checked to be the file the snapshot listed once it is open, so a file a compaction retires afterwards is still read as listed
        /// </summary>
        /// <returns>Why the version cannot be read as listed, or <c>null</c> when it can</returns>
        private async Task<string> OpenVersionAsync()
        {
            foreach(ListedFile listed in this.groupMonth.VersionFiles)
            {
                try
                {
                    this.versionFiles.Add(await ArchiveFileOpener.OpenAsync(listed.FilePath, this.handler.DayFileFormat).ConfigureAwait(false));
                }
                catch(Exception ex) when(SourceReads.IsUnreadable(ex))
                {
                    return Invariant($"{Path.GetFileName(listed.FilePath)} could not be read: {ex.Message}");
                }

                if(!listed.IsUnchanged())
                {
                    return Invariant($"{Path.GetFileName(listed.FilePath)} changed or was deleted after the export started.");
                }
            }

            return null;
        }

        /// <summary>
        /// Plans the symbol-days of the covered days, in file order: the version's, each overlaid by its day file
        /// </summary>
        /// <returns>Each symbol-day's day file, or <c>null</c> for the version's copy</returns>
        private SortedDictionary<SymbolDayKey, FoundDayFile> PlanSources()
        {
            SortedDictionary<SymbolDayKey, FoundDayFile> sources = new();
            foreach(IArchiveFileReader<TRecord> versionFile in this.versionFiles)
            {
                foreach(ArchiveIndexEntry entry in versionFile.Index.Entries.Where(entry => this.IsCovered(entry.Day)))
                {
                    sources[new SymbolDayKey(entry.Symbol, entry.Day)] = null;
                }
            }

            foreach(FoundDayFile dayFile in this.groupMonth.DayFiles)
            {
                sources[new SymbolDayKey(dayFile.RawSymbol, dayFile.Date.Day)] = dayFile;
            }

            return sources;
        }

        private bool IsCovered(int day)
        {
            DateOnly date = new(this.groupMonth.Year, this.groupMonth.Month, day);
            return date >= this.groupMonth.FirstDay && date <= this.groupMonth.LastDay;
        }

        /// <summary>
        /// Writes a file of symbol-days under a temporary name, then renames it into place; a source not as listed leaves the file out,
        /// and removes the partition folders made for it that nothing else is in
        /// </summary>
        private async Task WriteFileAsync(string relativePath, List<KeyValuePair<SymbolDayKey, FoundDayFile>> sources, CancellationToken cancellationToken)
        {
            string path = Path.Combine(this.run.ExportDirectory, relativePath);
            string temporaryPath = path + ExportJournal.TemporarySuffix;
            string journalPath = relativePath.Replace(Path.DirectorySeparatorChar, '/');
            this.run.OnFileStarting?.Invoke(journalPath);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            long symbolDayCount = 0;
            long rowCount;
            try
            {
                FileStream parquetFileStream = new(temporaryPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                await using(parquetFileStream.ConfigureAwait(false))
                {
                    rowCount = await ArchiveFile.WritePlainAsync(
                        parquetFileStream,
                        this.handler.RecordSchema,
                        this.LoadSymbolDaysAsync(sources, () => ++symbolDayCount, cancellationToken),
                        this.run.Settings).ConfigureAwait(false);

                    // on disk before it is published under its name
                    parquetFileStream.Flush(flushToDisk: true);
                }
            }
            catch(SourceNotAsListedException ex)
            {
                // a folder holding none of the manifest's files would stop the next Fixed run
                ExportJournal.DeleteFiles(this.run.ExportDirectory, new[] { journalPath });
                this.run.AddLeftOutFile(relativePath, ex.Message);
                return;
            }
            catch(Exception)
            {
                File.Delete(temporaryPath);
                throw;
            }

            File.Move(temporaryPath, path);
            DateOnly firstDay = new(this.groupMonth.Year, this.groupMonth.Month, sources.Min(source => source.Key.Day));
            DateOnly lastDay = new(this.groupMonth.Year, this.groupMonth.Month, sources.Max(source => source.Key.Day));
            FileInfo writtenFile = new(path);
            this.run.AddWrittenFile(new ExportedFile(relativePath, firstDay, lastDay, symbolDayCount, rowCount, writtenFile.Length, writtenFile.LastWriteTimeUtc));
        }

        /// <summary>
        /// Loads the symbol-days of a file in order: each whole, or an order-book day as one part per slice
        /// </summary>
        private async IAsyncEnumerable<ArchiveSymbolDay<TSource>> LoadSymbolDaysAsync(
            List<KeyValuePair<SymbolDayKey, FoundDayFile>> sources,
            Action onSymbolDayCounted,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach(KeyValuePair<SymbolDayKey, FoundDayFile> source in sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                DateTime date = new(this.groupMonth.Year, this.groupMonth.Month, source.Key.Day);
                IAsyncEnumerable<TRecord[]> slices = source.Value != null
                    ? this.ReadDayFileSlicesAsync(source.Value, cancellationToken)
                    : this.ReadVersionSlicesAsync(source.Key.Symbol, date, cancellationToken);
                await foreach(TRecord[] records in slices.ConfigureAwait(false))
                {
                    yield return new ArchiveSymbolDay<TSource>(source.Key.Symbol, date, records);
                }

                onSymbolDayCounted();
            }
        }

        /// <summary>
        /// Reads a day file a slice at a time when it is an order-book day file, else whole, checking once it is read that it is the file the snapshot listed
        /// </summary>
        private async IAsyncEnumerable<TRecord[]> ReadDayFileSlicesAsync(FoundDayFile dayFile, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if(!DbnDayFile.IsDbnDayFilePath(dayFile.FilePath))
            {
                yield return await this.ReadDayFileAsync(dayFile, cancellationToken).ConfigureAwait(false);
                yield break;
            }

            string dayFileName = Path.GetFileName(dayFile.FilePath);
            IAsyncEnumerable<TRecord[]> slices = DbnDayFile.ReadSlicesAsync(dayFile.FilePath, this.handler.DayFileFormat, null, cancellationToken);
            await foreach(TRecord[] records in this.ReadCheckedAsync(slices, dayFileName, Invariant($"{dayFileName} could not be read: ")).ConfigureAwait(false))
            {
                yield return records;
            }

            if(!new ListedFile(dayFile.FilePath, dayFile.Length, dayFile.LastWriteUtc).IsUnchanged())
            {
                throw new SourceNotAsListedException(Invariant($"{dayFileName} changed or was deleted after the export started."));
            }
        }

        /// <summary>
        /// Reads a symbol-day from the version as <see cref="ReadVersionAsync"/> does: an order-book day a slice at a time from a DbnPack file, else whole, as the other schemas'
        /// days are small enough to decode several slices at once
        /// </summary>
        private async IAsyncEnumerable<TRecord[]> ReadVersionSlicesAsync(string symbol, DateTime date, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            IArchiveFileReader<TRecord> versionFile = SourceReads.FindServedCopy(this.versionFiles, symbol, date.Day);
            if(!DbnDayFile.IsUsedFor(this.groupMonth.Schema) || versionFile is not DbnPackArchiveReader<TSource, TRecord> dbnPackFile)
            {
                yield return await this.ReadVersionAsync(symbol, date).ConfigureAwait(false);
                yield break;
            }

            string what = Invariant($"{symbol} {date:yyyy-MM-dd}");
            IAsyncEnumerable<TRecord[]> slices = dbnPackFile.ReadSymbolDaySlicesAsync(symbol, date, null, cancellationToken);
            await foreach(TRecord[] records in this.ReadCheckedAsync(slices, what, what + " could not be read from the archive: ").ConfigureAwait(false))
            {
                yield return records;
            }
        }

        /// <summary>
        /// Hands out slices as they are read, each checked to hold only records Parquet can hold; a slice that cannot be read leaves the file out
        /// </summary>
        /// <param name="slices">The slices</param>
        /// <param name="source">What the slices are read from, for a record Parquet cannot hold</param>
        /// <param name="unreadable">What a read failure's message follows</param>
        private async IAsyncEnumerable<TRecord[]> ReadCheckedAsync(IAsyncEnumerable<TRecord[]> slices, string source, string unreadable)
        {
            IAsyncEnumerator<TRecord[]> enumerator = slices.GetAsyncEnumerator();
            await using(enumerator.ConfigureAwait(false))
            {
                while(true)
                {
                    try
                    {
                        if(!await enumerator.MoveNextAsync().ConfigureAwait(false))
                        {
                            yield break;
                        }
                    }
                    catch(Exception ex) when(SourceReads.IsUnreadable(ex))
                    {
                        throw new SourceNotAsListedException(unreadable + ex.Message);
                    }

                    this.ThrowIfUnwritable(enumerator.Current, source);
                    yield return enumerator.Current;
                }
            }
        }

        private void ThrowIfUnwritable(TRecord[] records, string source)
        {
            foreach(TRecord record in records)
            {
                string problem = this.handler.RecordSchema.FindUnwritableValue(record);
                if(problem != null)
                {
                    throw new SourceNotAsListedException(Invariant($"{source} holds a record Parquet cannot hold: {problem}"));
                }
            }
        }

        /// <summary>
        /// Reads a day file, checking once it is read that it is the file the snapshot listed: a day file replaced while it was read was read whole as it was,
        /// but one replaced before it was opened was not
        /// </summary>
        private async Task<TRecord[]> ReadDayFileAsync(FoundDayFile dayFile, CancellationToken cancellationToken)
        {
            string dayFileName = Path.GetFileName(dayFile.FilePath);
            TRecord[] records;
            try
            {
                records = await DayFile.ReadAsync(dayFile.FilePath, this.handler.DayFileFormat, cancellationToken).ConfigureAwait(false);
            }
            catch(Exception ex) when(SourceReads.IsUnreadable(ex))
            {
                throw new SourceNotAsListedException(Invariant($"{dayFileName} could not be read: {ex.Message}"));
            }

            if(!new ListedFile(dayFile.FilePath, dayFile.Length, dayFile.LastWriteUtc).IsUnchanged())
            {
                throw new SourceNotAsListedException(Invariant($"{dayFileName} changed or was deleted after the export started."));
            }

            this.ThrowIfUnwritable(records, dayFileName);
            return records;
        }

        /// <summary>
        /// Reads a symbol-day from the version: the delta's copy when the delta lists the day, else the full file's
        /// </summary>
        private async Task<TRecord[]> ReadVersionAsync(string symbol, DateTime date)
        {
            IArchiveFileReader<TRecord> versionFile = SourceReads.FindServedCopy(this.versionFiles, symbol, date.Day);
            try
            {
                return await versionFile.ReadSymbolDayAsync(symbol, date).ConfigureAwait(false);
            }
            catch(Exception ex) when(SourceReads.IsUnreadable(ex))
            {
                throw new SourceNotAsListedException(Invariant($"{symbol} {date:yyyy-MM-dd} could not be read from the archive: {ex.Message}"));
            }
        }

        private string FileOf(DateOnly day)
        {
            return ExportPaths.FileOf(this.groupMonth.Dataset, this.groupMonth.Schema, this.run.Partitioning, day, this.groupMonth.Group);
        }

        /// <summary>
        /// Gets the path that names every file of the group-month: its month file, or its day files together
        /// </summary>
        private string GroupMonthPath()
        {
            return this.run.Partitioning == ExportPartitioning.Month
                ? this.FileOf(this.groupMonth.FirstDay)
                : ExportPaths.DayFilesOf(this.groupMonth.Dataset, this.groupMonth.Schema, this.groupMonth.Year, this.groupMonth.Month, this.groupMonth.Group);
        }

        /// <summary>
        /// A source of a file that is not as the snapshot listed it, or cannot be read: the file is left out
        /// </summary>
        private sealed class SourceNotAsListedException : Exception
        {
            public SourceNotAsListedException(string message)
                : base(message)
            {
            }
        }
    }
}
