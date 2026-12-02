using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.Caching.Compaction;
using Databento.CSharpApiClient.DataModel;

namespace Databento.CSharpApiClient.Caching.Export
{
    /// <summary>
    /// Exports one group-month of the snapshot to its partition files: each symbol-day as the cached client serves it, its day file if it
    /// has one, else its archive version's copy, the delta's over the full file's. A file whose sources are not all as listed is left out
    /// whole, and the cache is never changed.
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
                SortedDictionary<(string Symbol, int Day), FoundDayFile> sources = this.PlanSources();
                if(this.run.Partitioning == ExportPartitioning.Month)
                {
                    if(sources.Count > 0)
                    {
                        await this.WriteFileAsync(this.FileOf(this.groupMonth.FirstDay), sources.ToList(), cancellationToken).ConfigureAwait(false);
                    }

                    return;
                }

                foreach(IGrouping<int, KeyValuePair<(string Symbol, int Day), FoundDayFile>> day in sources.GroupBy(source => source.Key.Day).OrderBy(day => day.Key))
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

        private static bool IsUnreadable(Exception ex)
        {
            return ex is InvalidDataException || ex is JsonException || ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException;
        }

        private static int CompareInFileOrder((string Symbol, int Day) first, (string Symbol, int Day) second)
        {
            int bySymbol = string.CompareOrdinal(first.Symbol, second.Symbol);
            return bySymbol != 0 ? bySymbol : first.Day.CompareTo(second.Day);
        }

        /// <summary>
        /// Opens the version's files, full file then delta, each checked to be the file the snapshot listed once it is open, so a file a
        /// compaction retires afterwards is still read as listed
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
                catch(Exception ex) when(IsUnreadable(ex))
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
        private SortedDictionary<(string Symbol, int Day), FoundDayFile> PlanSources()
        {
            SortedDictionary<(string Symbol, int Day), FoundDayFile> sources = new(Comparer<(string Symbol, int Day)>.Create(CompareInFileOrder));
            foreach(IArchiveFileReader<TRecord> versionFile in this.versionFiles)
            {
                foreach(ArchiveIndexEntry entry in versionFile.Index.Entries.Where(entry => this.IsCovered(entry.Day)))
                {
                    sources[(entry.Symbol, entry.Day)] = null;
                }
            }

            foreach(FoundDayFile dayFile in this.groupMonth.DayFiles)
            {
                sources[(dayFile.RawSymbol, dayFile.Date.Day)] = dayFile;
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
        private async Task WriteFileAsync(string relativePath, List<KeyValuePair<(string Symbol, int Day), FoundDayFile>> sources, CancellationToken cancellationToken)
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
                    rowCount = await ArchiveFile.WritePlainAsync(parquetFileStream, this.handler.RecordSchema, this.LoadSymbolDaysAsync(sources, () => ++symbolDayCount, cancellationToken), this.run.Settings).ConfigureAwait(false);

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

        private async IAsyncEnumerable<ArchiveSymbolDay<TSource>> LoadSymbolDaysAsync(List<KeyValuePair<(string Symbol, int Day), FoundDayFile>> sources, Action onSymbolDayCounted, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach(KeyValuePair<(string Symbol, int Day), FoundDayFile> source in sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                DateTime date = new(this.groupMonth.Year, this.groupMonth.Month, source.Key.Day);
                TRecord[] records = source.Value != null
                    ? await this.ReadDayFileAsync(source.Value, cancellationToken).ConfigureAwait(false)
                    : await this.ReadVersionAsync(source.Key.Symbol, date).ConfigureAwait(false);
                onSymbolDayCounted();
                yield return new ArchiveSymbolDay<TSource>(source.Key.Symbol, date, records);
            }
        }

        /// <summary>
        /// Reads a day file, checking once it is read that it is the file the snapshot listed: a day file replaced while it was read was
        /// read whole as it was, but one replaced before it was opened was not
        /// </summary>
        private async Task<TRecord[]> ReadDayFileAsync(FoundDayFile dayFile, CancellationToken cancellationToken)
        {
            string dayFileName = Path.GetFileName(dayFile.FilePath);
            TRecord[] records;
            try
            {
                records = await DayFile.ReadAsync(dayFile.FilePath, this.handler.DayFileFormat, cancellationToken).ConfigureAwait(false);
            }
            catch(Exception ex) when(IsUnreadable(ex))
            {
                throw new SourceNotAsListedException(Invariant($"{dayFileName} could not be read: {ex.Message}"));
            }

            if(!new ListedFile(dayFile.FilePath, dayFile.Length, dayFile.LastWriteUtc).IsUnchanged())
            {
                throw new SourceNotAsListedException(Invariant($"{dayFileName} changed or was deleted after the export started."));
            }

            foreach(TRecord record in records)
            {
                string problem = this.handler.RecordSchema.FindUnwritableValue(record);
                if(problem != null)
                {
                    throw new SourceNotAsListedException(Invariant($"{dayFileName} holds a record Parquet cannot hold: {problem}"));
                }
            }

            return records;
        }

        /// <summary>
        /// Reads a symbol-day from the version: the delta's copy when the delta lists the day, else the full file's
        /// </summary>
        private async Task<TRecord[]> ReadVersionAsync(string symbol, DateTime date)
        {
            IArchiveFileReader<TRecord> versionFile = Enumerable.Range(0, this.versionFiles.Count).Reverse().Select(i => this.versionFiles[i]).First(candidate => candidate.Index.TryLocate(symbol, date.Day, out _));
            try
            {
                return await versionFile.ReadSymbolDayAsync(symbol, date).ConfigureAwait(false);
            }
            catch(Exception ex) when(IsUnreadable(ex))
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
