using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.Caching.Logging;
using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.Exceptions;

namespace Databento.CSharpApiClient.Caching.Client
{
    /// <summary>
    /// Streams an order-book range from the cache, so a day of several GB is never held whole. Each symbol's days are read in turn, a cached day a slice at a time;
    /// a day not cached is downloaded, one symbol-day per request, claimed as <see cref="GetAsync"/> claims it. A final day goes straight into its day file as it arrives and is then served
    /// from the file; a day not final, or one a bypass may not replace, is served as it arrives and not saved. The rules of what is final, the available end, empty days and refusals are
    /// <see cref="GetAsync"/>'s. Several symbols are merged by the time Databento filters on, a tie in the order the symbols were given.
    /// </summary>
    internal sealed partial class CachedTimeseries
    {
        /// <summary>
        /// The most records a day served as it is downloaded hands out at once
        /// </summary>
        private const int PassedThroughBatchSize = 4096;

        /// <summary>
        /// Streams a range; the arguments are checked now, the cache and Databento only once the records are asked for
        /// </summary>
        /// <param name="schema">Schema served; it must have a <see cref="CachedSchema{TSource, TRecord}.Stream"/></param>
        /// <param name="dataset">Databento dataset</param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The records of the range: each symbol's in the order Databento sent them, the symbols merged by time</returns>
        public IAsyncEnumerable<TSource> StreamAsync<TSource, TRecord>(
            CachedSchema<TSource, TRecord> schema,
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode,
            CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            List<string> distinctSymbols = CheckRange(dataset, symbols, startUtc, endUtc);
            if(!Enum.IsDefined(cacheMode))
            {
                throw new ArgumentOutOfRangeException(nameof(cacheMode), cacheMode, null);
            }

            cacheMode = NonOwnerRefusals.GetReadMode(this.options, cacheMode);
            return this.StreamCheckedAsync(schema, dataset, distinctSymbols, startUtc.UtcDateTime, endUtc.UtcDateTime, cacheMode, cancellationToken);
        }

        /// <summary>
        /// Streams a range whose arguments are checked, merging the symbols' streams: about one slice of each is held
        /// </summary>
        private async IAsyncEnumerable<TSource> StreamCheckedAsync<TSource, TRecord>(
            CachedSchema<TSource, TRecord> schema,
            string dataset,
            List<string> symbols,
            DateTime startUtc,
            DateTime endUtc,
            CacheMode cacheMode,
            [EnumeratorCancellation] CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            this.logger.TimeseriesRequested(schema.Name, dataset, symbols, startUtc, endUtc, cacheMode);
            List<DateTime> days = GetDays(startUtc, endUtc);
            if(cacheMode == CacheMode.CacheOnly)
            {
                await this.ThrowIfNotCachedAsync(schema, dataset, symbols, days, cancellationToken).ConfigureAwait(false);
            }

            Lazy<Task<DayAvailability>> spanAvailability = this.ReadAvailabilityOnce(schema.Name, dataset, days[0], days[^1], cancellationToken);

            List<IAsyncEnumerator<TRecord>> cursors = new();
            PriorityQueue<int, StreamHead> heads = new();
            try
            {
                for(int i = 0; i < symbols.Count; ++i)
                {
                    IAsyncEnumerator<TRecord> cursor = this.StreamSymbolAsync(schema, dataset, symbols[i], days, startUtc, endUtc, cacheMode, spanAvailability, cancellationToken)
                        .GetAsyncEnumerator(cancellationToken);
                    cursors.Add(cursor);
                    if(await cursor.MoveNextAsync().ConfigureAwait(false))
                    {
                        heads.Enqueue(i, new StreamHead(schema.Format.GetFilterTime(cursor.Current).Value, i));
                    }
                }

                while(heads.TryDequeue(out int i, out _))
                {
                    yield return cursors[i].Current;
                    if(await cursors[i].MoveNextAsync().ConfigureAwait(false))
                    {
                        heads.Enqueue(i, new StreamHead(schema.Format.GetFilterTime(cursors[i].Current).Value, i));
                    }
                }
            }
            finally
            {
                foreach(IAsyncEnumerator<TRecord> cursor in cursors)
                {
                    await cursor.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Throws when the cache lacks any symbol-day of a range, naming each one, before any record is served
        /// </summary>
        private async Task ThrowIfNotCachedAsync<TSource, TRecord>(
            CachedSchema<TSource, TRecord> schema,
            string dataset,
            List<string> symbols,
            List<DateTime> days,
            CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            List<SymbolDay> asked = symbols.SelectMany(symbol => days.Select(day => new SymbolDay(symbol, day))).ToList();
            HashSet<SymbolDay> pending = new(asked);
            await this.FindCachedAsync(schema, dataset, pending, cancellationToken).ConfigureAwait(false);

            // a day file there but not readable is found, yet would fail once the stream reaches it
            foreach(SymbolDay found in asked.Where(symbolDay => !pending.Contains(symbolDay)))
            {
                if(await this.CountCachedAsync(schema, dataset, found.Symbol, found.Day, cancellationToken).ConfigureAwait(false) == null)
                {
                    pending.Add(found);
                }
            }

            if(pending.Count > 0)
            {
                throw new NotCachedException(dataset, schema.Name, asked.Where(pending.Contains).Select(symbolDay => new KeyValuePair<string, DateTime>(symbolDay.Symbol, symbolDay.Day)));
            }
        }

        /// <summary>
        /// Streams a symbol's records of a range, day after day, trimmed to the range
        /// </summary>
        private async IAsyncEnumerable<TRecord> StreamSymbolAsync<TSource, TRecord>(
            CachedSchema<TSource, TRecord> schema,
            string dataset,
            string symbol,
            List<DateTime> days,
            DateTime startUtc,
            DateTime endUtc,
            CacheMode cacheMode,
            Lazy<Task<DayAvailability>> spanAvailability,
            [EnumeratorCancellation] CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            ArchiveTimeRange range = new(startUtc, endUtc);
            foreach(DateTime day in days)
            {
                await foreach(TRecord[] records in this.StreamSymbolDayAsync(schema, dataset, symbol, day, range, cacheMode, spanAvailability, cancellationToken).ConfigureAwait(false))
                {
                    foreach(TRecord record in records)
                    {
                        DateTime? time = schema.Format.GetFilterTime(record);
                        if(time >= startUtc && time < endUtc)
                        {
                            yield return record;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Streams a symbol-day: from the cache a slice at a time, else downloaded under a claim, so one request at a time downloads it. A day another request was downloading is looked for
        /// in the cache once that request is done; a bypass downloads it again.
        /// </summary>
        private async IAsyncEnumerable<TRecord[]> StreamSymbolDayAsync<TSource, TRecord>(
            CachedSchema<TSource, TRecord> schema,
            string dataset,
            string symbol,
            DateTime day,
            ArchiveTimeRange range,
            CacheMode cacheMode,
            Lazy<Task<DayAvailability>> spanAvailability,
            [EnumeratorCancellation] CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            bool readCache = cacheMode != CacheMode.Bypass;
            while(true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if(readCache)
                {
                    CachedDaySlices<TRecord> cached = await this.store.OpenSlicesAsync(schema, this.store.GetMonthFolder(dataset, schema.Name, day), symbol, day, range, cancellationToken)
                        .ConfigureAwait(false);
                    if(cached != null)
                    {
                        await using(cached.ConfigureAwait(false))
                        {
                            await foreach(TRecord[] slice in cached.Slices.ConfigureAwait(false))
                            {
                                yield return slice;
                            }
                        }

                        yield break;
                    }

                    if(cacheMode == CacheMode.CacheOnly)
                    {
                        throw new NotCachedException(dataset, schema.Name, new[] { new KeyValuePair<string, DateTime>(symbol, day) });
                    }
                }

                DayDownload<TRecord> download = await this.DownloadClaimedDayAsync(schema, dataset, symbol, day, cacheMode, spanAvailability, cancellationToken).ConfigureAwait(false);
                if(download == null)
                {
                    readCache = cacheMode == CacheMode.Use;
                    continue;
                }

                await using(download.ConfigureAwait(false))
                {
                    if(download.ServeFromCache)
                    {
                        CachedDaySlices<TRecord> saved = await this.store.OpenSlicesAsync(schema, this.store.GetMonthFolder(dataset, schema.Name, day), symbol, day, range, cancellationToken)
                            .ConfigureAwait(false)
                            ?? throw new IOException(Invariant($"{symbol} {day:yyyy-MM-dd} {schema.Name} of {dataset} was saved, but the cache cannot read it back."));
                        await using(saved.ConfigureAwait(false))
                        {
                            await foreach(TRecord[] slice in saved.Slices.ConfigureAwait(false))
                            {
                                yield return slice;
                            }
                        }
                    }
                    else if(download.Records != null)
                    {
                        await foreach(TRecord[] batch in BatchAsync(download.Records.ReadAllAsync()).ConfigureAwait(false))
                        {
                            yield return batch;
                        }
                    }

                    download.ThrowIfRefused();
                }

                yield break;
            }
        }

        /// <summary>
        /// Saves the missing symbol-days of a streamed schema for <see cref="EnsureCachedAsync"/>, one symbol-day per request as <see cref="StreamAsync"/> downloads them, serving none:
        /// a day another request was downloading is looked for in the cache once that request is done. With <see cref="AvailableEndRefusal.Throw"/>, a refusal past the available end
        /// is thrown once every other symbol-day is done.
        /// </summary>
        /// <returns>The earliest available end a download was cut at, or <c>null</c> when none was cut</returns>
        private async Task<DateTime?> EnsureStreamedAsync<TSource, TRecord>(
            CachedSchema<TSource, TRecord> schema,
            string dataset,
            List<SymbolDay> missing,
            Action<int> onSymbolDaysDone,
            CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            DateTime? cutAtUtc = null;
            DayDownload<TRecord> refused = null;
            Lazy<Task<DayAvailability>> spanAvailability = missing.Count == 0
                ? null
                : this.ReadAvailabilityOnce(schema.Name, dataset, missing.Min(symbolDay => symbolDay.Day), missing.Max(symbolDay => symbolDay.Day), cancellationToken);
            foreach(SymbolDay symbolDay in missing)
            {
                while(true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    DayDownload<TRecord> download = await this.DownloadClaimedDayAsync(schema, dataset, symbolDay.Symbol, symbolDay.Day, CacheMode.Use, spanAvailability, cancellationToken)
                        .ConfigureAwait(false);
                    if(download == null)
                    {
                        HashSet<SymbolDay> waited = new() { symbolDay };
                        await this.FindCachedAsync(schema, dataset, waited, cancellationToken).ConfigureAwait(false);
                        if(waited.Count == 0)
                        {
                            break;
                        }

                        continue;
                    }

                    // a day not final is passed through to a stream; here no record of it is read
                    await download.DisposeAsync().ConfigureAwait(false);
                    cutAtUtc = download.CutAtUtc < cutAtUtc || cutAtUtc == null ? download.CutAtUtc : cutAtUtc;
                    refused ??= download.IsRefused ? download : null;
                    break;
                }

                onSymbolDaysDone?.Invoke(1);
            }

            refused?.ThrowIfRefused();
            return cutAtUtc;
        }

        /// <summary>
        /// Reads, with <see cref="CachedDatabentoClientOptions.CheckAvailabilityFirst"/>, the availability of a call's days once, when its first download needs it, for every symbol-day
        /// it downloads: a request per symbol-day would ask Databento for its dataset range as often
        /// </summary>
        private Lazy<Task<DayAvailability>> ReadAvailabilityOnce(string schema, string dataset, DateTime firstDay, DateTime lastDay, CancellationToken cancellationToken)
        {
            return new Lazy<Task<DayAvailability>>(() => this.availability.GetDayAvailabilityAsync(this.jsonClient, dataset, schema, firstDay, lastDay, cancellationToken));
        }

        /// <summary>
        /// Downloads a symbol-day under its claim, so one request at a time downloads it
        /// </summary>
        /// <returns>The download, or <c>null</c> when another request held the claim, once that request has released it</returns>
        private async Task<DayDownload<TRecord>> DownloadClaimedDayAsync<TSource, TRecord>(
            CachedSchema<TSource, TRecord> schema,
            string dataset,
            string symbol,
            DateTime day,
            CacheMode cacheMode,
            Lazy<Task<DayAvailability>> spanAvailability,
            CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            string claimKey = this.GetClaimKey(dataset, schema.Name, new SymbolDay(symbol, day));
            if(!Claims.TryClaim(claimKey, out Task released))
            {
                this.logger.WaitingForDownload(1, schema.Name, dataset);
                await released.WaitAsync(cancellationToken).ConfigureAwait(false);
                return null;
            }

            try
            {
                return await this.DownloadDayAsync(schema, dataset, symbol, day, cacheMode, spanAvailability, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Claims.Release(claimKey);
            }
        }

        /// <summary>
        /// Downloads a claimed symbol-day, cut at the available end as <see cref="DownloadClaimedAsync"/> cuts a chunk, and saves it when it is final: a day with records straight into its day file,
        /// an empty day as the policies say. A bypass replaces a cached day only when Databento's condition for the day is <c>available</c>, read before the records are written.
        /// </summary>
        /// <returns>Where the day is served from: the cache, or the records as they arrive</returns>
        private async Task<DayDownload<TRecord>> DownloadDayAsync<TSource, TRecord>(
            CachedSchema<TSource, TRecord> schema,
            string dataset,
            string symbol,
            DateTime day,
            CacheMode cacheMode,
            Lazy<Task<DayAvailability>> spanAvailability,
            CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            DateTimeOffset nowUtc = this.options.Clock.GetUtcNow();
            bool checkFirst = this.options.CheckAvailabilityFirst;
            DayAvailability dayAvailability = checkFirst ? await spanAvailability.Value.ConfigureAwait(false) : null;
            DateTime dayEndUtc = GetDayEnd(day);
            DateTime endUtc = this.availableEnds.Cut(schema.Name, dataset, dayEndUtc, dayAvailability, nowUtc);
            DatabentoHttpException refusal = null;
            OpenedDownload<TRecord> opened = null;
            if(endUtc > day)
            {
                try
                {
                    opened = await this.OpenDownloadAsync(schema, dataset, symbol, day, endUtc, !checkFirst, cancellationToken).ConfigureAwait(false);
                }
                catch(DatabentoHttpException ex) when(!checkFirst && IsPastAvailableEnd(ex))
                {
                    DateTime? availableEndUtc = await this.availableEnds.ReadAsync(schema.Name, dataset, cancellationToken).ConfigureAwait(false);
                    if(availableEndUtc == null)
                    {
                        throw;
                    }

                    // cut at the end just read and sent once more: a second refusal propagates
                    endUtc = availableEndUtc < endUtc ? availableEndUtc.Value : endUtc;
                    refusal = ex;
                    opened = endUtc > day ? await this.OpenDownloadAsync(schema, dataset, symbol, day, endUtc, false, cancellationToken).ConfigureAwait(false) : null;
                }
            }

            // thrown once the day is served, with AvailableEndRefusal.Throw
            Exception pastEndRefusal = null;
            if(!checkFirst && endUtc < dayEndUtc)
            {
                if(this.options.AvailableEndRefusal == AvailableEndRefusal.Throw)
                {
                    pastEndRefusal = refusal ?? AvailableEndMemory.CreatePastEndRefusal(schema.Name, dataset, day, dayEndUtc, endUtc);
                }
                else if(IsSettled(day, nowUtc, this.options.SettleDelay))
                {
                    this.logger.SettledDaysPastAvailableEnd(1, schema.Name, dataset, day, day, endUtc);
                }
            }

            DateTime? cutAtUtc = endUtc < dayEndUtc ? endUtc : null;
            if(opened == null)
            {
                this.logger.NotAvailableYet(schema.Name, dataset, new[] { symbol }, day, endUtc);
                return new DayDownload<TRecord>(false, null, pastEndRefusal) { CutAtUtc = cutAtUtc };
            }

            DayFinality finality = new(nowUtc, this.options.SettleDelay, endUtc, dayAvailability);
            try
            {
                DayDownload<TRecord> download = opened.HasRecords
                    ? await this.SaveDownloadAsync(schema, dataset, symbol, day, opened, finality, cacheMode == CacheMode.Bypass, pastEndRefusal, cancellationToken).ConfigureAwait(false)
                    : await this.ServeEmptyDayAsync(schema, dataset, symbol, day, opened, finality, cacheMode == CacheMode.Bypass, pastEndRefusal, cancellationToken).ConfigureAwait(false);
                download.CutAtUtc = cutAtUtc;
                return download;
            }
            catch
            {
                await opened.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>
        /// Saves a downloaded day with records into its day file as they arrive when it is final, and a bypass may replace the cached day; else serves the records as they arrive
        /// </summary>
        private async Task<DayDownload<TRecord>> SaveDownloadAsync<TSource, TRecord>(
            CachedSchema<TSource, TRecord> schema,
            string dataset,
            string symbol,
            DateTime day,
            OpenedDownload<TRecord> opened,
            DayFinality finality,
            bool bypass,
            Exception pastEndRefusal,
            CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            if(!finality.IsFinal(day))
            {
                this.LogNotFinal(symbol, day, schema.Name, finality);
                return new DayDownload<TRecord>(false, opened, pastEndRefusal);
            }

            // with CheckAvailabilityFirst, a final day was already found available; a cached day that can't be read was dropped and is saved over as any missing day
            int? cachedCount = bypass ? await this.CountCachedAsync(schema, dataset, symbol, day, cancellationToken).ConfigureAwait(false) : null;
            if(cachedCount != null && finality.Availability == null)
            {
                string notAvailableReason = await this.GetNotAvailableReasonAsync(schema.Name, dataset, day, cancellationToken).ConfigureAwait(false);
                if(notAvailableReason != null)
                {
                    this.logger.BypassNotReplaced(symbol, day, schema.Name, notAvailableReason);
                    return new DayDownload<TRecord>(false, opened, pastEndRefusal);
                }
            }

            await using(opened.ConfigureAwait(false))
            {
                bool saved = await this.store.SaveStreamAsync(schema.Format, dataset, symbol, day, opened.ReadAllAsync(), bypass, cancellationToken).ConfigureAwait(false);
                if(saved && cachedCount != null)
                {
                    this.logger.BypassReplaced(symbol, day, schema.Name, cachedCount.Value, opened.RecordCount);
                }
            }

            return new DayDownload<TRecord>(true, null, pastEndRefusal);
        }

        /// <summary>
        /// Serves a downloaded day of no records, saving it empty as <see cref="ServeChunkAsync"/> saves one: a bypass of a cached day keeps it or replaces it as
        /// <see cref="CachedDatabentoClientOptions.BypassMissAction"/> says, any other empty day is saved as the empty-day policy says, and either save only for a day Databento finds available
        /// </summary>
        private async Task<DayDownload<TRecord>> ServeEmptyDayAsync<TSource, TRecord>(
            CachedSchema<TSource, TRecord> schema,
            string dataset,
            string symbol,
            DateTime day,
            OpenedDownload<TRecord> opened,
            DayFinality finality,
            bool bypass,
            Exception pastEndRefusal,
            CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            await opened.DisposeAsync().ConfigureAwait(false);
            SymbolDay symbolDay = new(symbol, day);
            bool final = finality.IsFinal(day);
            int? cachedCount = bypass ? await this.CountCachedAsync(schema, dataset, symbol, day, cancellationToken).ConfigureAwait(false) : null;
            if(cachedCount.HasValue)
            {
                if(this.options.BypassMissAction == BypassMissAction.KeepCached || !final)
                {
                    this.logger.BypassKeptCached(symbol, day, schema.Name);
                    return new DayDownload<TRecord>(true, null, pastEndRefusal);
                }

                GuardedSave<TRecord> replace = new(symbolDay, new List<TRecord>(), "a bypass answered no records, so it replaces the cached day", cachedCount);
                await this.SaveIfAvailableAsync(schema.Format, dataset, new List<GuardedSave<TRecord>> { replace }, bypass, cancellationToken).ConfigureAwait(false);
                return new DayDownload<TRecord>(false, null, pastEndRefusal);
            }

            if(!final)
            {
                this.LogNotFinal(symbol, day, schema.Name, finality);
            }
            else if(this.options.EmptyDayPolicy == EmptyDayPolicy.Never)
            {
                this.logger.EmptyDayNotSaved(symbol, day, schema.Name, "EmptyDayPolicy is Never");
            }
            else if(this.options.EmptyDayPolicy == EmptyDayPolicy.CacheAlways || opened.NotListed)
            {
                string reason = this.options.EmptyDayPolicy == EmptyDayPolicy.CacheAlways ? "EmptyDayPolicy is CacheAlways" : "it was not listed";
                await this.SaveIfAvailableAsync(schema.Format, dataset, new List<GuardedSave<TRecord>> { new(symbolDay, new List<TRecord>(), reason, null) }, bypass, cancellationToken)
                    .ConfigureAwait(false);
            }
            else if((await this.ConfirmNotListedAsync(dataset, schema.Name, new List<SymbolDay> { symbolDay }, cancellationToken).ConfigureAwait(false)).Count > 0)
            {
                await this.SaveIfAvailableAsync(schema.Format, dataset, new List<GuardedSave<TRecord>> { new(symbolDay, new List<TRecord>(), "it was not listed", null) }, bypass, cancellationToken)
                    .ConfigureAwait(false);
            }

            return new DayDownload<TRecord>(false, null, pastEndRefusal);
        }

        /// <summary>
        /// Hands out records as they arrive in batches of at most <see cref="PassedThroughBatchSize"/>
        /// </summary>
        private static async IAsyncEnumerable<TRecord[]> BatchAsync<TRecord>(IAsyncEnumerable<TRecord> records)
        {
            List<TRecord> batch = new(PassedThroughBatchSize);
            await foreach(TRecord record in records.ConfigureAwait(false))
            {
                batch.Add(record);
                if(batch.Count == PassedThroughBatchSize)
                {
                    yield return batch.ToArray();
                    batch.Clear();
                }
            }

            if(batch.Count > 0)
            {
                yield return batch.ToArray();
            }
        }

        /// <summary>
        /// Counts the records of a cached symbol-day from its index, reading none, for what a bypass would replace
        /// </summary>
        /// <returns>The day's records, or <c>null</c> when it is not cached</returns>
        private async Task<int?> CountCachedAsync<TSource, TRecord>(CachedSchema<TSource, TRecord> schema, string dataset, string symbol, DateTime day, CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            CachedDaySlices<TRecord> cached = await this.store.OpenSlicesAsync(schema, this.store.GetMonthFolder(dataset, schema.Name, day), symbol, day, null, cancellationToken, logServed: false)
                .ConfigureAwait(false);
            if(cached == null)
            {
                return null;
            }

            await using(cached.ConfigureAwait(false))
            {
                return cached.RecordCount;
            }
        }

        /// <summary>
        /// Reads Databento's condition for a day, for a bypass about to replace a cached day
        /// </summary>
        /// <returns>Why the day may not be replaced, or <c>null</c> when its condition is <c>available</c></returns>
        private async Task<string> GetNotAvailableReasonAsync(string schema, string dataset, DateTime day, CancellationToken cancellationToken)
        {
            IReadOnlyDictionary<DateTime, string> notFinalConditions;
            try
            {
                notFinalConditions = await this.availability.GetNotFinalAsync(this.jsonClient, dataset, new[] { day }, cancellationToken).ConfigureAwait(false);
            }
            catch(Exception ex) when(!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                this.logger.ConditionsReadFailed(1, schema, dataset, ex);
                return "Databento's condition for the day could not be read";
            }

            if(!notFinalConditions.TryGetValue(day, out string condition))
            {
                return null;
            }

            return condition == null ? "Databento lists no condition for the day, nor for a later one" : Invariant($"Databento's condition for the day is {condition}");
        }

        /// <summary>
        /// Sends a symbol-day's request and reads up to its first record, which is where Databento's refusal of it shows. A symbology refusal is looked up: a symbol confirmed not listed
        /// answers no records, else the refusal is thrown. A failure is logged as <see cref="DownloadChunkAsync"/> logs one.
        /// </summary>
        private async Task<OpenedDownload<TRecord>> OpenDownloadAsync<TSource, TRecord>(
            CachedSchema<TSource, TRecord> schema,
            string dataset,
            string symbol,
            DateTime startUtc,
            DateTime endUtc,
            bool pastEndHandled,
            CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            string[] symbols = { symbol };
            long startTimestamp = this.options.Clock.GetTimestamp();
            Exception unresolvedRefusal = null;
            try
            {
                try
                {
                    this.logger.Requesting(schema.Name, dataset, symbols, startUtc.Date, endUtc.AddTicks(-1).Date, startUtc, endUtc);
                    IAsyncEnumerator<TRecord> records = schema.Stream(this.dbnClient, new RangeRequest(dataset, symbols, startUtc, endUtc, cancellationToken))
                        .GetAsyncEnumerator(cancellationToken);
                    try
                    {
                        bool hasRecords = await records.MoveNextAsync().ConfigureAwait(false);
                        return new OpenedDownload<TRecord>(
                            records,
                            hasRecords,
                            false,
                            count => this.logger.Downloaded(count, schema.Name, dataset, count > 0 ? 1 : 0, 1, this.options.Clock.GetElapsedTime(startTimestamp)));
                    }
                    catch
                    {
                        await records.DisposeAsync().ConfigureAwait(false);
                        throw;
                    }
                }
                catch(DatabentoHttpException ex) when(IsSymbologyRefusal(ex))
                {
                    SymbolListing listing = await SymbolListing.ResolveAsync(
                        this.jsonClient,
                        dataset,
                        symbols,
                        startUtc.Date,
                        endUtc.AddTicks(-1).Date,
                        this.options.MaxSymbolsPerRequest,
                        cancellationToken).ConfigureAwait(false);
                    if(!listing.IsConfirmedNotListed(symbol))
                    {
                        this.logger.RefusalUnresolved(schema.Name, dataset, 1, ex.Message);
                        unresolvedRefusal = ex;
                        throw;
                    }

                    this.logger.RefusedNoneListed(schema.Name, dataset, 1, ex.Message);
                    return OpenedDownload<TRecord>.OfNotListed();
                }
            }
            catch(Exception ex) when(!ReferenceEquals(ex, unresolvedRefusal)
                && !(pastEndHandled && ex is DatabentoHttpException http && IsPastAvailableEnd(http))
                && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                this.logger.DownloadFailed(schema.Name, dataset, symbols, this.options.Clock.GetElapsedTime(startTimestamp), ex);
                throw;
            }
        }

        /// <summary>
        /// The time a symbol's next record is filtered on, and the symbol's place among those given, which orders a tie
        /// </summary>
        private readonly record struct StreamHead(DateTime Time, int SymbolIndex) : IComparable<StreamHead>
        {
            public int CompareTo(StreamHead other)
            {
                int byTime = this.Time.CompareTo(other.Time);
                return byTime != 0 ? byTime : this.SymbolIndex.CompareTo(other.SymbolIndex);
            }
        }

        /// <summary>
        /// A symbol-day's request sent and read up to its first record: the records still to come, or none for a symbol confirmed not listed
        /// </summary>
        private sealed class OpenedDownload<TRecord> : IAsyncDisposable
        {
            private readonly IAsyncEnumerator<TRecord> records;

            private readonly Action<int> onEnded;

            private bool disposed;

            public OpenedDownload(IAsyncEnumerator<TRecord> records, bool hasRecords, bool notListed, Action<int> onEnded)
            {
                this.records = records;
                this.HasRecords = hasRecords;
                this.NotListed = notListed;
                this.onEnded = onEnded;
            }

            /// <summary>
            /// Gets whether Databento answered at least one record.
            /// </summary>
            public bool HasRecords { get; }

            /// <summary>
            /// Gets whether Databento refused the symbol and the lookup confirmed it was not listed, so there are no records.
            /// </summary>
            public bool NotListed { get; }

            /// <summary>
            /// Gets how many records <see cref="ReadAllAsync"/> read, once it has read them all.
            /// </summary>
            public int RecordCount { get; private set; }

            public static OpenedDownload<TRecord> OfNotListed()
            {
                return new OpenedDownload<TRecord>(null, false, true, null);
            }

            /// <summary>
            /// Reads the records, the first one already read among them; read once
            /// </summary>
            public async IAsyncEnumerable<TRecord> ReadAllAsync()
            {
                if(!this.HasRecords)
                {
                    yield break;
                }

                int count = 1;
                yield return this.records.Current;
                while(await this.records.MoveNextAsync().ConfigureAwait(false))
                {
                    ++count;
                    yield return this.records.Current;
                }

                this.RecordCount = count;
                this.onEnded?.Invoke(count);
            }

            public async ValueTask DisposeAsync()
            {
                if(!this.disposed && this.records != null)
                {
                    this.disposed = true;
                    await this.records.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// What a symbol-day's download leaves to serve: the cache, the records as they arrive, or nothing; and a refusal past the available end to throw once the day is served
        /// </summary>
        private sealed class DayDownload<TRecord> : IAsyncDisposable
        {
            private readonly Exception pastEndRefusal;

            public DayDownload(bool serveFromCache, OpenedDownload<TRecord> records, Exception pastEndRefusal)
            {
                this.ServeFromCache = serveFromCache;
                this.Records = records;
                this.pastEndRefusal = pastEndRefusal;
            }

            /// <summary>
            /// Gets whether the day is served from the cache: saved just now, or a cached day a bypass kept.
            /// </summary>
            public bool ServeFromCache { get; }

            /// <summary>
            /// Gets the records to serve as they arrive, or <c>null</c> when there are none to serve so.
            /// </summary>
            public OpenedDownload<TRecord> Records { get; }

            /// <summary>
            /// Gets the available end the download was cut at, or <c>null</c> when it was not cut.
            /// </summary>
            public DateTime? CutAtUtc { get; set; }

            /// <summary>
            /// Gets whether a refusal past the available end is to be thrown once the day is served.
            /// </summary>
            public bool IsRefused => this.pastEndRefusal != null;

            public void ThrowIfRefused()
            {
                if(this.pastEndRefusal != null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(this.pastEndRefusal);
                }
            }

            public ValueTask DisposeAsync()
            {
                return this.Records?.DisposeAsync() ?? ValueTask.CompletedTask;
            }
        }
    }
}
