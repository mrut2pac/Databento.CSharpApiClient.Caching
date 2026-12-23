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
    /// all files together when split by size; a streamed schema's are instead spilled into a scratch file per symbol-day as they are read, then written into their day files one at a time.
    /// </summary>
    internal sealed class BatchIngestion
    {
        /// <summary>
        /// What a spill folder's name starts with, which tells it from the batch jobs' download folders beside it
        /// </summary>
        private const string SpillFolderPrefix = "spill_";

        /// <summary>
        /// How long ago a spill folder was last written for it to count as left behind by a process that ended
        /// </summary>
        private static readonly TimeSpan StaleSpillAge = TimeSpan.FromDays(1);

        private readonly CachedDatabentoClientOptions options;

        private readonly DatabentoHistoricalJsonClient jsonClient;

        private readonly SymbolDayStore store;

        public BatchIngestion(CachedDatabentoClientOptions options, DatabentoHistoricalJsonClient jsonClient, SymbolDayStore store)
        {
            this.options = options;
            this.jsonClient = jsonClient;
            this.store = store;
        }

        public async Task<BatchCounts> IngestAsync<TSource, TRecord>(CachedSchema<TSource, TRecord> schema, BatchFolder folder, Action onFileRead, CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            BatchCounts counts = new();
            List<DateTime> finalDays = folder.GetFinalDays(this.options.Clock.GetUtcNow(), this.options.SettleDelay, out List<DateTime> leftOut);
            counts.DaysLeftOut.UnionWith(leftOut);
            if(finalDays.Count == 0)
            {
                return counts;
            }

            SymbolDayRun run = new(folder, finalDays);
            if(schema.Streams)
            {
                await this.SaveSpilledAsync(schema, run, counts, onFileRead, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await this.SaveReadWholeAsync(schema, run, counts, onFileRead, cancellationToken).ConfigureAwait(false);
            }

            await this.SaveEmptyDaysAsync(schema, run, counts, cancellationToken).ConfigureAwait(false);
            return counts;
        }

        /// <summary>
        /// Gets the folder a batch job's files are downloaded into, and a batch file's scratch files are spilled into: <see cref="CachedDatabentoClientOptions.BatchDownloadFolder"/>,
        /// else a folder of the system's temporary folder
        /// </summary>
        internal static string GetWorkFolder(CachedDatabentoClientOptions options)
        {
            return options.BatchDownloadFolder ?? Path.Combine(Path.GetTempPath(), "Databento.CSharpApiClient.Caching");
        }

        /// <summary>
        /// Deletes the spill folders of the work folder last written more than <see cref="StaleSpillAge"/> ago, which a process that ended mid-ingest left behind. A spill folder in use
        /// is kept: its open files stop the delete on Windows, and elsewhere they stay readable, the folder made again for the next symbol-day.
        /// </summary>
        private static void DeleteStaleSpillFolders(string workFolder, DateTime nowUtc)
        {
            if(!Directory.Exists(workFolder))
            {
                return;
            }

            foreach(string spillFolder in Directory.EnumerateDirectories(workFolder, SpillFolderPrefix + "*"))
            {
                try
                {
                    if(nowUtc - Directory.GetLastWriteTimeUtc(spillFolder) > StaleSpillAge)
                    {
                        Directory.Delete(spillFolder, recursive: true);
                    }
                }
                catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException)
                {
                    // in use, or another ingest deleted it first
                }
            }
        }

        /// <summary>
        /// Groups a folder's data files as they are read: all together when split by size, as a day's records may span several, else each on its own
        /// </summary>
        private static IEnumerable<IReadOnlyList<string>> GetFileGroups(BatchFolder folder)
        {
            return folder.SplitBySize ? new[] { folder.DataFiles } : folder.DataFiles.Select(filePath => (IReadOnlyList<string>)new[] { filePath });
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
            foreach(IReadOnlyList<string> fileGroup in GetFileGroups(run.Folder))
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
        /// Reads each data file, all files together when split by size, once as a stream, spilling its records in the order read into a scratch file per symbol-day, then writes
        /// each scratch file into its day file, one at a time. Memory holds about one slice of records and at most 512 more per symbol-day of the group, however the files are split,
        /// and no day is saved before all its records are read. A symbol-day the cache already holds is not spilled.
        /// </summary>
        /// <exception cref="InvalidDataException">A data file cannot be read, or a record holds a value DBN cannot hold: no day of its group is saved when it fails while the group is read,
        /// and the days written before are kept when it fails while they are written</exception>
        private async Task SaveSpilledAsync<TSource, TRecord>(CachedSchema<TSource, TRecord> schema, SymbolDayRun run, BatchCounts counts, Action onFileRead, CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            string workFolder = GetWorkFolder(this.options);
            DeleteStaleSpillFolders(workFolder, this.options.Clock.GetUtcNow().UtcDateTime);
            foreach(IReadOnlyList<string> fileGroup in GetFileGroups(run.Folder))
            {
                SymbolDaySpill<TSource, TRecord> spill = new(schema.Format, run.Folder.Dataset, Path.Combine(workFolder, Invariant($"{SpillFolderPrefix}{Guid.NewGuid():N}")));
                await using(spill.ConfigureAwait(false))
                {
                    // whether each symbol-day found is spilled, or left as the cache holds it
                    Dictionary<SymbolDay, bool> spilled = new();
                    foreach(string filePath in fileGroup)
                    {
                        await foreach(TRecord record in this.ReadRecordsAsync(schema, run, filePath, cancellationToken).ConfigureAwait(false))
                        {
                            SymbolDay symbolDay = GetSymbolDay(schema, record);
                            if(!spilled.TryGetValue(symbolDay, out bool isSpilled))
                            {
                                isSpilled = !await this.IsCachedAsync(schema, run, symbolDay).ConfigureAwait(false);
                                spilled.Add(symbolDay, isSpilled);
                            }

                            if(isSpilled)
                            {
                                await spill.AddAsync(symbolDay, record, cancellationToken).ConfigureAwait(false);
                            }
                        }

                        onFileRead?.Invoke();
                    }

                    foreach(KeyValuePair<SymbolDay, bool> found in spilled.OrderBy(found => found.Key.Day).ThenBy(found => found.Key.Symbol, StringComparer.Ordinal))
                    {
                        run.HandledSymbolDays.Add(found.Key);
                        if(found.Value && await this.store.SaveStreamAsync(
                            schema.Format,
                            run.Folder.Dataset,
                            found.Key.Symbol,
                            found.Key.Day,
                            spill.ReadAsync(found.Key, cancellationToken),
                            false,
                            cancellationToken).ConfigureAwait(false))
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
                // the DBN reader decompresses a file itself, and reports one cut short or damaged as InvalidDataException; the JSON reader takes plain JSON only
                bool isDbn = BatchFolder.IsDbn(path);
                Stream recordStream = !isDbn && BatchFolder.IsZstd(path) ? new DecompressionStream(dataFileStream) : dataFileStream;
                try
                {
                    Func<Stream, CancellationToken, IAsyncEnumerable<TRecord>> readRecords = isDbn ? schema.Format.ReadDbn : schema.Format.ReadJsonAsync;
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
