// Ignore Spelling: Bbo Cbbo Tcbbo Tbbo Ohlcv Mbo

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Archive.DbnPack;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.DataModel;


namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// A schema the cached client serves, as the benchmark reads it: a symbol-day through the client, a day file directly, and the record fields a read is checked on.
    /// An order-book schema is read an hour at a time through the client's stream, as a front-month day of it is several GB.
    /// </summary>
    internal sealed class RecordSchema
    {
        private static readonly Dictionary<string, RecordSchema> ByName = new[]
        {
            Create(DayFileFormats.Cbbo1Sec, (client, dataset, symbols, start, end, ct) => client.GetCbbo1sAsync(dataset, symbols, start, end, CacheMode.CacheOnly, ct)),
            Create(DayFileFormats.Cbbo1Min, (client, dataset, symbols, start, end, ct) => client.GetCbbo1mAsync(dataset, symbols, start, end, CacheMode.CacheOnly, ct)),
            Create(DayFileFormats.Bbo1Sec, (client, dataset, symbols, start, end, ct) => client.GetBbo1sAsync(dataset, symbols, start, end, CacheMode.CacheOnly, ct)),
            Create(DayFileFormats.Bbo1Min, (client, dataset, symbols, start, end, ct) => client.GetBbo1mAsync(dataset, symbols, start, end, CacheMode.CacheOnly, ct)),
            Create(DayFileFormats.Tcbbo, (client, dataset, symbols, start, end, ct) => client.GetTcbboAsync(dataset, symbols, start, end, CacheMode.CacheOnly, ct)),
            Create(DayFileFormats.Trades, (client, dataset, symbols, start, end, ct) => client.GetTradesAsync(dataset, symbols, start, end, CacheMode.CacheOnly, ct)),
            Create(DayFileFormats.Ohlcv1Sec, (client, dataset, symbols, start, end, ct) => client.GetOhlcv1sAsync(dataset, symbols, start, end, CacheMode.CacheOnly, ct)),
            Create(DayFileFormats.Ohlcv1Min, (client, dataset, symbols, start, end, ct) => client.GetOhlcv1mAsync(dataset, symbols, start, end, CacheMode.CacheOnly, ct)),
            Create(DayFileFormats.Ohlcv1Hour, (client, dataset, symbols, start, end, ct) => client.GetOhlcv1hAsync(dataset, symbols, start, end, CacheMode.CacheOnly, ct)),
            Create(DayFileFormats.Ohlcv1Day, (client, dataset, symbols, start, end, ct) => client.GetOhlcv1dAsync(dataset, symbols, start, end, CacheMode.CacheOnly, ct)),
            Create(DayFileFormats.Statistics, (client, dataset, symbols, start, end, ct) => client.GetStatisticsAsync(dataset, symbols, start, end, CacheMode.CacheOnly, ct)),
            Create(DayFileFormats.Tbbo, (client, dataset, symbols, start, end, ct) => client.GetTbboAsync(dataset, symbols, start, end, CacheMode.CacheOnly, ct)),
            Create(DayFileFormats.Imbalance, (client, dataset, symbols, start, end, ct) => client.GetImbalanceAsync(dataset, symbols, start, end, CacheMode.CacheOnly, ct)),
            Create(DayFileFormats.Status, (client, dataset, symbols, start, end, ct) => client.GetStatusAsync(dataset, symbols, start, end, CacheMode.CacheOnly, ct)),
            Create(
                DayFileFormats.Mbo,
                (client, dataset, symbols, start, end, ct) => client.GetMboAsync(dataset, symbols, start, end, CacheMode.CacheOnly, ct),
                (client, dataset, symbol, start, end, ct) => client.StreamMboAsync(dataset, symbol, start, end, CacheMode.CacheOnly, ct)),
        }.ToDictionary(schema => schema.Name, StringComparer.Ordinal);

        private readonly Func<CachedDatabentoClient, string, IReadOnlyList<string>, DateTimeOffset, DateTimeOffset, CancellationToken, Task> startCached;

        private readonly Func<Task, IRecord[]> recordsOf;

        private readonly Func<string, CancellationToken, Task<IRecord[]>> readDayFile;

        private readonly Func<SymbolDay, string, int?, CancellationToken, Task<TransportDay>> readTransportDay;

        private readonly Func<CachedDatabentoClient, string, string, DateTimeOffset, DateTimeOffset, CancellationToken, IAsyncEnumerable<IRecord>> streamCached;

        private readonly Func<string, SymbolHour, CancellationToken, Task<IRecord[]>> readDayFileHour;

        private readonly Func<IRecord, DateTime?> getFilterTime;

        private RecordSchema(
            string name,
            Type recordInterface,
            Func<CachedDatabentoClient, string, IReadOnlyList<string>, DateTimeOffset, DateTimeOffset, CancellationToken, Task> startCached,
            Func<Task, IRecord[]> recordsOf,
            Func<string, CancellationToken, Task<IRecord[]>> readDayFile,
            Func<SymbolDay, string, int?, CancellationToken, Task<TransportDay>> readTransportDay,
            Func<CachedDatabentoClient, string, string, DateTimeOffset, DateTimeOffset, CancellationToken, IAsyncEnumerable<IRecord>> streamCached,
            Func<string, SymbolHour, CancellationToken, Task<IRecord[]>> readDayFileHour,
            Func<IRecord, DateTime?> getFilterTime)
        {
            this.Name = name;
            this.RecordInterface = recordInterface;
            this.startCached = startCached;
            this.recordsOf = recordsOf;
            this.readDayFile = readDayFile;
            this.readTransportDay = readTransportDay;
            this.streamCached = streamCached;
            this.readDayFileHour = readDayFileHour;
            this.getFilterTime = getFilterTime;

            // every value of the schema's record interface but the symbol, which a day file of a download without map_symbols does not hold
            this.Fields = recordInterface.GetProperties()
                .Concat(recordInterface.GetInterfaces().SelectMany(baseInterface => baseInterface.GetProperties()))
                .Where(property => property.Name != nameof(IRecord.Symbol))
                .ToArray();
        }

        /// <summary>
        /// Gets Databento's name of the schema, e.g. <c>cbbo-1m</c>.
        /// </summary>
        public string Name { get; }

        /// <summary>
        /// Gets the interface every record of the schema carries, whichever class reads it, e.g. <see cref="ICbboRecord"/>.
        /// </summary>
        public Type RecordInterface { get; }

        /// <summary>
        /// Gets the values a read is checked on: the record interface's, the symbol left out.
        /// </summary>
        public IReadOnlyList<PropertyInfo> Fields { get; }

        /// <summary>
        /// Gets whether the schema is an order book's, read an hour at a time through <see cref="StreamCachedAsync"/>: <c>mbo</c>.
        /// </summary>
        public bool IsOrderBook => this.streamCached != null;

        /// <summary>
        /// Finds a schema the cached client serves
        /// </summary>
        /// <returns><c>false</c> for a schema the cache does not hold, such as <c>definition</c></returns>
        public static bool TryGet(string name, out RecordSchema schema)
        {
            return ByName.TryGetValue(name ?? string.Empty, out schema);
        }

        /// <summary>
        /// Gets a schema the cached client serves
        /// </summary>
        /// <exception cref="ArgumentException">The cache does not hold the schema</exception>
        public static RecordSchema Get(string name)
        {
            return TryGet(name, out RecordSchema schema) ? schema : throw new ArgumentException(Invariant($"The cache holds no {name} records."), nameof(name));
        }

        /// <summary>
        /// Starts a read of a symbol-day through the cached client, one call for its UTC day in <see cref="CacheMode.CacheOnly"/>, as a caller asks for it. The task returned is the client's own,
        /// so timing it measures the client and nothing of the benchmark's.
        /// </summary>
        /// <returns>The read, whose records <see cref="RecordsOf"/> gets once it completes</returns>
        public Task StartReadCached(CachedDatabentoClient client, SymbolDay symbolDay, CancellationToken cancellationToken)
        {
            DateTimeOffset start = new(symbolDay.Day, TimeSpan.Zero);
            return this.startCached(client, symbolDay.Dataset, new[] { symbolDay.Symbol }, start, start.AddDays(1), cancellationToken);
        }

        /// <summary>
        /// Gets the records of a completed read that <see cref="StartReadCached"/> started
        /// </summary>
        public IRecord[] RecordsOf(Task completedRead)
        {
            return this.recordsOf(completedRead);
        }

        /// <summary>
        /// Reads a symbol-day through the cached client, as <see cref="StartReadCached"/> does, and gets its records
        /// </summary>
        public async Task<IRecord[]> ReadCachedAsync(CachedDatabentoClient client, SymbolDay symbolDay, CancellationToken cancellationToken)
        {
            Task read = this.StartReadCached(client, symbolDay, cancellationToken);
            await read.ConfigureAwait(false);
            return this.RecordsOf(read);
        }

        /// <summary>
        /// Streams an hour of a symbol-day through the cached client in <see cref="CacheMode.CacheOnly"/>, as a caller reads an order book, counting its records as they come
        /// </summary>
        /// <param name="client">The client</param>
        /// <param name="hour">The hour</param>
        /// <param name="keep">Whether the records are kept, for a check, or only counted, so the read holds what the stream holds and no more</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <exception cref="InvalidOperationException">The schema is not an order book's</exception>
        public async Task<StreamedRead> StreamCachedAsync(CachedDatabentoClient client, SymbolHour hour, bool keep, CancellationToken cancellationToken)
        {
            if(!this.IsOrderBook)
            {
                throw new InvalidOperationException(Invariant($"{this.Name} is read a day at a time, not streamed by the hour."));
            }

            List<IRecord> kept = keep ? new List<IRecord>() : null;
            long count = 0;
            DateTimeOffset start = new(hour.StartUtc, TimeSpan.Zero);
            await foreach(IRecord record in this.streamCached(client, hour.SymbolDay.Dataset, hour.SymbolDay.Symbol, start, start.AddHours(1), cancellationToken).ConfigureAwait(false))
            {
                ++count;
                kept?.Add(record);
            }

            return new StreamedRead(count, kept?.ToArray());
        }

        /// <summary>
        /// Reads the records of an hour of a day file of the schema directly, past the cached client: those whose filter time falls in it, read from the slices that cover it
        /// </summary>
        public Task<IRecord[]> ReadDayFileHourAsync(string path, SymbolHour hour, CancellationToken cancellationToken)
        {
            return this.readDayFileHour(path, hour, cancellationToken);
        }

        /// <summary>
        /// Keeps the records of a day whose filter time falls in an hour of it, in their order
        /// </summary>
        public IRecord[] InHour(IEnumerable<IRecord> records, SymbolHour hour)
        {
            return records.Where(record => this.getFilterTime(record) is DateTime time && time >= hour.StartUtc && time < hour.EndUtc).ToArray();
        }

        /// <summary>
        /// Reads a day file of the schema directly, past the cached client
        /// </summary>
        public Task<IRecord[]> ReadDayFileAsync(string path, CancellationToken cancellationToken)
        {
            return this.readDayFile(path, cancellationToken);
        }

        /// <summary>
        /// Reads a day file of the schema directly, past the cached client, as the transport step sends it: its DBN's records, and how many of them each slice holds as compaction cuts them
        /// </summary>
        /// <param name="symbolDay">The symbol-day the day file holds</param>
        /// <param name="path">The day file</param>
        /// <param name="cancellationToken">Cancellation token</param>
        public Task<TransportDay> ReadTransportDayAsync(SymbolDay symbolDay, string path, CancellationToken cancellationToken)
        {
            return this.readTransportDay(symbolDay, path, null, cancellationToken);
        }

        /// <summary>
        /// Reads one whole UTC hour of a day file of the schema, as <see cref="ReadTransportDayAsync"/> reads its day: the records whose filter time falls in an hour picked at random
        /// among the hours that have any, the same one for the same seed, cut into slices as compaction would cut them
        /// </summary>
        /// <param name="symbolDay">The symbol-day the day file holds</param>
        /// <param name="path">The day file</param>
        /// <param name="seed">The seed of the hour's choice</param>
        /// <param name="cancellationToken">Cancellation token</param>
        public Task<TransportDay> ReadTransportHourAsync(SymbolDay symbolDay, string path, int seed, CancellationToken cancellationToken)
        {
            return this.readTransportDay(symbolDay, path, seed, cancellationToken);
        }

        /// <param name="format">The schema's day files</param>
        /// <param name="read">The client's call that reads a range of the schema</param>
        /// <param name="stream">The client's call that streams a range of one symbol, for an order-book schema; <c>null</c> for a schema read a day at a time</param>
        private static RecordSchema Create<TSource, TRecord>(
            DayFileFormat<TSource, TRecord> format,
            Func<CachedDatabentoClient, string, IReadOnlyList<string>, DateTimeOffset, DateTimeOffset, CancellationToken, Task<TSource[]>> read,
            Func<CachedDatabentoClient, string, string, DateTimeOffset, DateTimeOffset, CancellationToken, IAsyncEnumerable<TSource>> stream = null)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            Func<IRecord, DateTime?> getFilterTime = record => format.GetFilterTime((TSource)record);
            return new RecordSchema(
                format.Schema,
                typeof(TSource),
                (client, dataset, symbols, start, end, ct) => read(client, dataset, symbols, start, end, ct),
                completedRead => ((Task<TSource[]>)completedRead).Result,
                async (path, ct) => await DayFile.ReadAsync(path, format, ct).ConfigureAwait(false),
                (symbolDay, path, hourSeed, ct) => ReadTransportDayAsync(format, symbolDay, path, hourSeed, ct),
                stream,
                async (path, hour, ct) =>
                {
                    TRecord[] covering = await DayFile.ReadAsync(path, format, ct, range: new ArchiveTimeRange(hour.StartUtc, hour.EndUtc)).ConfigureAwait(false);
                    return covering.Where(record => format.GetFilterTime(record) is DateTime time && time >= hour.StartUtc && time < hour.EndUtc).ToArray<IRecord>();
                },
                getFilterTime);
        }

        /// <param name="hourSeed">The seed of the hour to keep, or <c>null</c> for the whole day</param>
        private static async Task<TransportDay> ReadTransportDayAsync<TSource, TRecord>(
            DayFileFormat<TSource, TRecord> format,
            SymbolDay symbolDay,
            string path,
            int? hourSeed,
            CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            TRecord[] records = await DayFile.ReadAsync(path, format, cancellationToken).ConfigureAwait(false);
            long[] dayFilterTicks = records.Select(record => format.GetFilterTime(record)?.Ticks ?? long.MinValue).ToArray();
            DateTime? hour = null;
            if(hourSeed.HasValue)
            {
                DateTime[] hours = records.Select(record => format.GetFilterTime(record))
                    .Where(time => time.HasValue)
                    .Select(time => new DateTime(time.Value.Ticks - (time.Value.Ticks % TimeSpan.TicksPerHour), DateTimeKind.Utc))
                    .Distinct()
                    .Order()
                    .ToArray();
                // a day with no record in any hour is an hour of nothing, kept as the first hour there is, before the day
                hour = hours.Length == 0 ? DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc) : hours[new Random(hourSeed.Value).Next(hours.Length)];
                records = records.Where(record => format.GetFilterTime(record) is DateTime time && time >= hour && time < hour.Value.AddHours(1)).ToArray();
            }

            // the DBN compaction encodes, from the records, whatever form or DBN version the day file was written in
            byte[] dbnBytes = await DayFile.EncodeDbnAsync(format, symbolDay.Dataset, symbolDay.Symbol, symbolDay.Day, records, cancellationToken).ConfigureAwait(false);

            // a schema kept in whole-day blocks has one slice of every record, so only a shorter slice needs the cut
            DbnPackSliceLength sliceLength = DbnPackArchive.GetSliceLength(format.Schema);
            int[] sliceRecordCounts = sliceLength == DbnPackSliceLength.Day
                ? (records.Length == 0 ? Array.Empty<int>() : new[] { records.Length })
                : DbnPackArchive.SliceDay(format, symbolDay.Symbol, symbolDay.Day, records, dbnBytes, sliceLength).Slices.Select(slice => slice.RecordCount).ToArray();
            return new TransportDay(dbnBytes, DbnBlock.FindRecordsOffset(dbnBytes), sliceRecordCounts, symbolDay, dayFilterTicks, hour);
        }
    }
}
