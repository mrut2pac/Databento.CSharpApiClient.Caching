using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.Caching.Logging;
using Databento.CSharpApiClient.DataModel;

using ZstdSharp;

namespace Databento.CSharpApiClient.Caching.Client
{
    /// <summary>
    /// Saves a batch folder as day files: its records split by symbol and by the UTC day the schema's filter timestamp falls on, for the final days its range holds whole,
    /// then its symbol-days without records as <see cref="EmptyDayPolicy"/> says. A symbol-day the cache already holds is left as it is. Each data file is read whole before its days are saved,
    /// all files together when split by size; a streamed schema's files, split by symbol and by day, are instead streamed into their day files as they are read.
    /// </summary>
    internal sealed class BatchIngestion
    {
        private readonly CachedDatabentoClientOptions options;

        private readonly DatabentoJsonClient jsonClient;

        private readonly SymbolDayStore store;

        public BatchIngestion(CachedDatabentoClientOptions options, DatabentoJsonClient jsonClient, SymbolDayStore store)
        {
            this.options = options;
            this.jsonClient = jsonClient;
            this.store = store;
        }

        public async Task<BatchCounts> IngestAsync<TSource, TRecord>(CachedSchema<TSource, TRecord> schema, BatchFolder folder, Action onFileRead, CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            if(schema.Streams && !folder.SplitBySymbolAndDay)
            {
                throw new NotSupportedException(
                    Invariant($"A batch folder of {schema.Name} is taken only split by symbol and by day, so each file holds one symbol-day; ")
                    + "use EnsureCachedAsync, which saves it a symbol-day at a time.");
            }

            BatchCounts counts = new();
            List<DateTime> finalDays = folder.GetFinalDays(out List<DateTime> leftOut);
            counts.DaysLeftOut.UnionWith(leftOut);
            if(finalDays.Count == 0)
            {
                return counts;
            }

            SymbolDayRun run = new(folder, finalDays);
            if(schema.Streams)
            {
                await this.SaveStreamedAsync(schema, run, counts, onFileRead, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await this.SaveReadWholeAsync(schema, run, counts, onFileRead, cancellationToken).ConfigureAwait(false);
            }

            await this.SaveEmptyDaysAsync(schema, run, counts, cancellationToken).ConfigureAwait(false);
            return counts;
        }

        /// <summary>
        /// Gets the symbol-day of a record read: its symbol, and the UTC day of its filter timestamp
        /// </summary>
        private static SymbolDay GetSymbolDay<TSource, TRecord>(CachedSchema<TSource, TRecord> schema, TRecord record)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            return new SymbolDay(record.Symbol, DateTime.SpecifyKind(schema.Format.GetFilterTime(record).Value.Date, DateTimeKind.Utc));
        }

        /// <summary>
        /// Reads each data file whole, all files together when split by size, then saves its symbol-days
        /// </summary>
        private async Task SaveReadWholeAsync<TSource, TRecord>(CachedSchema<TSource, TRecord> schema, SymbolDayRun run, BatchCounts counts, Action onFileRead, CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            BatchFolder folder = run.Folder;
            IEnumerable<IReadOnlyList<string>> fileGroups = folder.SplitBySize ? new[] { folder.DataFiles } : folder.DataFiles.Select(filePath => (IReadOnlyList<string>)new[] { filePath });
            foreach(IReadOnlyList<string> fileGroup in fileGroups)
            {
                Dictionary<SymbolDay, List<TRecord>> buckets = new();
                foreach(string filePath in fileGroup)
                {
                    await this.ReadFileAsync(schema, run, filePath, buckets, cancellationToken).ConfigureAwait(false);
                    onFileRead?.Invoke();
                }

                foreach(KeyValuePair<SymbolDay, List<TRecord>> bucket in buckets.OrderBy(bucket => bucket.Key.Day).ThenBy(bucket => bucket.Key.Symbol, StringComparer.Ordinal))
                {
                    run.HandledSymbolDays.Add(bucket.Key);
                    if(await this.SaveNewAsync(schema, run, bucket.Key, bucket.Value, cancellationToken).ConfigureAwait(false))
                    {
                        ++counts.Saved;
                    }
                    else
                    {
                        ++counts.AlreadyCached;
                    }
                }
            }
        }

        /// <summary>
        /// Streams the data files' records, in the files' order, into the day file of their symbol-day as they are read, so memory holds about one slice of records whatever a file's size.
        /// A symbol-day's records run on into the next file when split by size; a file holding records of a second symbol-day, or a symbol-day found again after another, is refused.
        /// The day file being written then is dropped, and so is the one this ingest saved of a symbol-day found again, so no part of a day is kept.
        /// </summary>
        /// <exception cref="NotSupportedException">A data file holds more than one symbol-day</exception>
        private async Task SaveStreamedAsync<TSource, TRecord>(CachedSchema<TSource, TRecord> schema, SymbolDayRun run, BatchCounts counts, Action onFileRead, CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            DataFilePosition position = new();
            HashSet<SymbolDay> saved = new();
            IAsyncEnumerator<TRecord> records = this.ReadFilesAsync(schema, run, position, onFileRead, cancellationToken).GetAsyncEnumerator(cancellationToken);
            await using(records.ConfigureAwait(false))
            {
                bool more = await records.MoveNextAsync().ConfigureAwait(false);
                while(more)
                {
                    SymbolDay symbolDay = GetSymbolDay(schema, records.Current);
                    if(!run.HandledSymbolDays.Add(symbolDay))
                    {
                        this.DropSaved(schema.Name, run, saved, symbolDay);
                        throw NotOneSymbolDayAFile(position.Path, symbolDay, "again, after records of another symbol-day");
                    }

                    // the symbol-day's records, ending where the next symbol-day's begin, which only the start of a file may
                    async IAsyncEnumerable<TRecord> TakeSymbolDayAsync()
                    {
                        while(true)
                        {
                            yield return records.Current;
                            string path = position.Path;
                            more = await records.MoveNextAsync().ConfigureAwait(false);
                            if(!more)
                            {
                                yield break;
                            }

                            SymbolDay next = GetSymbolDay(schema, records.Current);
                            if(next != symbolDay)
                            {
                                if(string.Equals(position.Path, path, StringComparison.Ordinal))
                                {
                                    this.DropSaved(schema.Name, run, saved, next);
                                    throw NotOneSymbolDayAFile(path, next, Invariant($"after records of {symbolDay.Symbol} on {symbolDay.Day:yyyy-MM-dd}"));
                                }

                                yield break;
                            }
                        }
                    }

                    if(await this.IsCachedAsync(schema, run, symbolDay).ConfigureAwait(false))
                    {
                        await foreach(TRecord _ in TakeSymbolDayAsync().ConfigureAwait(false))
                        {
                            // a day the cache holds is left as it is
                        }

                        ++counts.AlreadyCached;
                    }
                    else if(await this.store.SaveStreamAsync(schema.Format, run.Folder.Dataset, symbolDay.Symbol, symbolDay.Day, TakeSymbolDayAsync(), false, cancellationToken).ConfigureAwait(false))
                    {
                        saved.Add(symbolDay);
                        ++counts.Saved;
                    }
                    else
                    {
                        ++counts.AlreadyCached;
                    }
                }
            }
        }

        /// <summary>
        /// Deletes the day file this ingest saved of a symbol-day found again, which holds only its records read before
        /// </summary>
        private void DropSaved(string schema, SymbolDayRun run, HashSet<SymbolDay> saved, SymbolDay symbolDay)
        {
            if(saved.Remove(symbolDay))
            {
                File.Delete(DayFileName.GetPath(run.GetMonthFolder(this.store, schema, symbolDay.Day).DirectoryPath, symbolDay.Symbol, symbolDay.Day, this.store.Cutoff, DbnDayFile.Extension));
            }
        }

        private static NotSupportedException NotOneSymbolDayAFile(string path, SymbolDay symbolDay, string where)
        {
            return new NotSupportedException(
                Invariant($"{Path.GetFileName(path)} holds records of {symbolDay.Symbol} on {symbolDay.Day:yyyy-MM-dd} {where}: a batch file of this schema is taken only holding one symbol-day; ")
                + "use EnsureCachedAsync, which saves it a symbol-day at a time.");
        }

        /// <summary>
        /// Reads every data file's records of the final days, as <see cref="ReadRecordsAsync"/> does, telling the file each comes from
        /// </summary>
        private async IAsyncEnumerable<TRecord> ReadFilesAsync<TSource, TRecord>(
            CachedSchema<TSource, TRecord> schema,
            SymbolDayRun run,
            DataFilePosition position,
            Action onFileRead,
            [EnumeratorCancellation] CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            foreach(string path in run.Folder.DataFiles)
            {
                position.Path = path;
                await foreach(TRecord record in this.ReadRecordsAsync(schema, run, path, cancellationToken).ConfigureAwait(false))
                {
                    yield return record;
                }

                onFileRead?.Invoke();
            }
        }

        /// <summary>
        /// Reads a data file's records into the buckets of the final days
        /// </summary>
        private async Task ReadFileAsync<TSource, TRecord>(
            CachedSchema<TSource, TRecord> schema,
            SymbolDayRun run,
            string path,
            Dictionary<SymbolDay, List<TRecord>> buckets,
            CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            await foreach(TRecord record in this.ReadRecordsAsync(schema, run, path, cancellationToken).ConfigureAwait(false))
            {
                SymbolDay symbolDay = GetSymbolDay(schema, record);
                if(!buckets.TryGetValue(symbolDay, out List<TRecord> records))
                {
                    records = new List<TRecord>();
                    buckets.Add(symbolDay, records);
                }

                records.Add(record);
            }
        }

        /// <summary>
        /// Reads a data file's records of the final days and the folder's symbols, each under its symbol: the record's own, else the one the symbology lookup gives its instrument id that day
        /// </summary>
        private async IAsyncEnumerable<TRecord> ReadRecordsAsync<TSource, TRecord>(
            CachedSchema<TSource, TRecord> schema,
            SymbolDayRun run,
            string path,
            [EnumeratorCancellation] CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            FileStream dataFileStream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            await using(dataFileStream.ConfigureAwait(false))
            {
                Stream recordStream = BatchFolder.IsZstd(path) ? new DecompressionStream(dataFileStream) : dataFileStream;
                try
                {
                    Func<Stream, CancellationToken, IAsyncEnumerable<TRecord>> readRecords = BatchFolder.IsDbn(path) ? schema.Format.ReadDbn : schema.Format.ReadJsonAsync;
                    await foreach(TRecord record in readRecords(recordStream, cancellationToken).ConfigureAwait(false))
                    {
                        DateTime? filterTime = schema.Format.GetFilterTime(record);
                        if(!filterTime.HasValue)
                        {
                            continue;
                        }

                        DateTime day = DateTime.SpecifyKind(filterTime.Value.Date, DateTimeKind.Utc);
                        if(!run.FinalDays.Contains(day))
                        {
                            continue;
                        }

                        string symbol = record.Symbol;
                        if(symbol == null)
                        {
                            SymbolListing listing = await this.GetListingAsync(run, cancellationToken).ConfigureAwait(false);
                            symbol = listing.FindSymbol(record.InstrumentId, day);
                            if(symbol == null)
                            {
                                continue;
                            }

                            schema.SetSymbol(record, symbol);
                        }

                        if(!run.Symbols.Contains(symbol))
                        {
                            continue;
                        }

                        yield return record;
                    }
                }
                finally
                {
                    if(recordStream != dataFileStream)
                    {
                        await recordStream.DisposeAsync().ConfigureAwait(false);
                    }
                }
            }
        }

        /// <summary>
        /// Saves a symbol-day unless the cache already holds it
        /// </summary>
        /// <returns><c>true</c> when it was saved</returns>
        private async Task<bool> SaveNewAsync<TSource, TRecord>(
            CachedSchema<TSource, TRecord> schema,
            SymbolDayRun run,
            SymbolDay symbolDay,
            IReadOnlyList<TRecord> records,
            CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            if(await this.IsCachedAsync(schema, run, symbolDay).ConfigureAwait(false))
            {
                return false;
            }

            return await this.store.SaveAsync(schema.Format, run.Folder.Dataset, symbolDay.Symbol, symbolDay.Day, records, false, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Tells whether the cache holds a symbol-day. Its records are paid for, so an archive file another handle holds counts as not holding it: the day file saved is served ahead of the archive.
        /// </summary>
        private async Task<bool> IsCachedAsync<TSource, TRecord>(CachedSchema<TSource, TRecord> schema, SymbolDayRun run, SymbolDay symbolDay)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            try
            {
                return await this.store.ContainsAsync(schema, run.GetMonthFolder(this.store, schema.Name, symbolDay.Day), symbolDay.Symbol, symbolDay.Day).ConfigureAwait(false);
            }
            catch(IOException ex) when(HeldFileRetry.IsSharingViolation(ex))
            {
                return false;
            }
        }

        /// <summary>
        /// Saves as empty, as <see cref="EmptyDayPolicy"/> says, the final symbol-days the folder holds no records for and the cache does not hold;
        /// under <see cref="EmptyDayPolicy.CacheWhenNotListed"/> only those the symbology lookup confirms were not listed. A day whose archive file another handle holds is left:
        /// an empty day file would be served ahead of any records the archive holds for it.
        /// </summary>
        private async Task SaveEmptyDaysAsync<TSource, TRecord>(CachedSchema<TSource, TRecord> schema, SymbolDayRun run, BatchCounts counts, CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            SymbolListing listing = null;
            bool lookupFailed = false;
            foreach(DateTime day in run.FinalDays.OrderBy(day => day))
            {
                foreach(string symbol in run.Folder.Symbols)
                {
                    SymbolDay symbolDay = new(symbol, day);
                    if(run.HandledSymbolDays.Contains(symbolDay))
                    {
                        continue;
                    }

                    bool cached;
                    try
                    {
                        cached = await this.store.ContainsAsync(schema, run.GetMonthFolder(this.store, schema.Name, day), symbol, day).ConfigureAwait(false);
                    }
                    catch(IOException ex) when(HeldFileRetry.IsSharingViolation(ex))
                    {
                        this.options.Logger.EmptyDayNotSaved(symbol, day, schema.Name, "an archive file of its month is held by another process");
                        continue;
                    }

                    if(cached)
                    {
                        ++counts.AlreadyCached;
                        continue;
                    }

                    if(this.options.EmptyDayPolicy == EmptyDayPolicy.Never)
                    {
                        this.options.Logger.EmptyDayNotSaved(symbol, day, schema.Name, "EmptyDayPolicy is Never");
                        continue;
                    }

                    if(this.options.EmptyDayPolicy == EmptyDayPolicy.CacheWhenNotListed)
                    {
                        if(listing == null && !lookupFailed)
                        {
                            try
                            {
                                listing = await this.GetListingAsync(run, cancellationToken).ConfigureAwait(false);
                            }
                            catch(Exception ex) when(SymbolListing.IsLookupFailure(ex, cancellationToken))
                            {
                                this.options.Logger.BatchEmptyDaysLookupFailed(run.Folder.Symbols.Count, ex.Message);
                                lookupFailed = true;
                            }
                        }

                        if(listing == null || !listing.IsConfirmedNotListed(symbol, day))
                        {
                            this.options.Logger.EmptyDayNotSaved(symbol, day, schema.Name, lookupFailed ? "the symbology lookup failed" : "the symbology lookup has not confirmed it was not listed");
                            continue;
                        }
                    }

                    if(await this.store.SaveAsync(
                        schema.Format,
                        run.Folder.Dataset,
                        symbol,
                        day,
                        Array.Empty<TRecord>(),
                        false,
                        cancellationToken,
                        this.options.EmptyDayPolicy == EmptyDayPolicy.CacheAlways ? "EmptyDayPolicy is CacheAlways" : "it was not listed").ConfigureAwait(false))
                    {
                        ++counts.SavedEmpty;
                    }
                    else
                    {
                        ++counts.AlreadyCached;
                    }
                }
            }
        }

        /// <summary>
        /// Looks the folder's symbols up over its final days, once per folder
        /// </summary>
        private async Task<SymbolListing> GetListingAsync(SymbolDayRun run, CancellationToken cancellationToken)
        {
            run.Listing ??= await SymbolListing.ResolveAsync(
                this.jsonClient,
                run.Folder.Dataset,
                run.Folder.Symbols.ToList(),
                run.FinalDays.Min(),
                run.FinalDays.Max(),
                this.options.MaxSymbolsPerRequest,
                cancellationToken).ConfigureAwait(false);
            return run.Listing;
        }

        /// <summary>
        /// The data file a streamed read is in
        /// </summary>
        private sealed class DataFilePosition
        {
            public string Path { get; set; }
        }

        /// <summary>
        /// What one folder's ingestion keeps as it goes: its final days and symbols, the symbol-days it has handled, the month folders it has looked in, and the symbology lookup once made
        /// </summary>
        private sealed class SymbolDayRun
        {
            private readonly Dictionary<DateTime, CacheMonthFolder> months = new();

            public SymbolDayRun(BatchFolder folder, List<DateTime> finalDays)
            {
                this.Folder = folder;
                this.FinalDays = new HashSet<DateTime>(finalDays);
                this.Symbols = new HashSet<string>(folder.Symbols, StringComparer.Ordinal);
            }

            public BatchFolder Folder { get; }

            public HashSet<DateTime> FinalDays { get; }

            public HashSet<string> Symbols { get; }

            public HashSet<SymbolDay> HandledSymbolDays { get; } = new HashSet<SymbolDay>();

            public SymbolListing Listing { get; set; }

            public CacheMonthFolder GetMonthFolder(SymbolDayStore store, string schema, DateTime day)
            {
                DateTime month = new(day.Year, day.Month, 1);
                if(!this.months.TryGetValue(month, out CacheMonthFolder folder))
                {
                    folder = store.GetMonthFolder(this.Folder.Dataset, schema, day);
                    this.months.Add(month, folder);
                }

                return folder;
            }
        }
    }
}
