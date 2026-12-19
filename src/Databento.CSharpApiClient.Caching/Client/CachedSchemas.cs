// Ignore Spelling: Bbo Cbbo Tcbbo Tbbo Ohlcv

using System;
using System.Collections.Generic;
using System.Linq;

using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;

namespace Databento.CSharpApiClient.Caching.Client
{
    /// <summary>
    /// The schemas the cached client serves, and so the schemas its calls download, buy and ingest: the archive has columns for more, which no call offers. A record's day is the UTC date of
    /// <c>ts_recv</c> where the schema has it and of <c>ts_event</c> for OHLCV, the timestamp Databento filters a range on and cuts a batch job's daily files by.
    /// </summary>
    internal static class CachedSchemas
    {
        public static readonly CachedSchema<ICbboRecord, CbboRecordDbn> Cbbo1Sec = new(
            DayFileFormats.Cbbo1Sec,
            (record, symbol) => record.Symbol = symbol,
            (client, request) => client.GetCbbo1sAsync(request.Dataset, request.Symbols, request.StartUtc, request.EndUtc, request.CancellationToken));

        public static readonly CachedSchema<ICbboRecord, CbboRecordDbn> Cbbo1Min = new(
            DayFileFormats.Cbbo1Min,
            (record, symbol) => record.Symbol = symbol,
            (client, request) => client.GetCbbo1mAsync(request.Dataset, request.Symbols, request.StartUtc, request.EndUtc, request.CancellationToken));

        public static readonly CachedSchema<IBboRecord, BboRecordDbn> Bbo1Sec = new(
            DayFileFormats.Bbo1Sec,
            (record, symbol) => record.Symbol = symbol,
            (client, request) => client.GetBbo1sAsync(request.Dataset, request.Symbols, request.StartUtc, request.EndUtc, request.CancellationToken));

        public static readonly CachedSchema<IBboRecord, BboRecordDbn> Bbo1Min = new(
            DayFileFormats.Bbo1Min,
            (record, symbol) => record.Symbol = symbol,
            (client, request) => client.GetBbo1mAsync(request.Dataset, request.Symbols, request.StartUtc, request.EndUtc, request.CancellationToken));

        public static readonly CachedSchema<ITcbboRecord, TcbboRecordDbn> Tcbbo = new(
            DayFileFormats.Tcbbo,
            (record, symbol) => record.Symbol = symbol,
            (client, request) => client.GetTcbboAsync(request.Dataset, request.Symbols, request.StartUtc, request.EndUtc, request.CancellationToken));

        public static readonly CachedSchema<ITradeRecord, TradeRecordDbn> Trades = new(
            DayFileFormats.Trades,
            (record, symbol) => record.Symbol = symbol,
            (client, request) => client.GetTradesAsync(request.Dataset, request.Symbols, request.StartUtc, request.EndUtc, request.CancellationToken));

        public static readonly CachedSchema<IOhlcvRecord, OhlcvRecordDbn> Ohlcv1Sec = new(
            DayFileFormats.Ohlcv1Sec,
            (record, symbol) => record.Symbol = symbol,
            (client, request) => client.GetOhlcv1sAsync(request.Dataset, request.Symbols, request.StartUtc, request.EndUtc, request.CancellationToken));

        public static readonly CachedSchema<IOhlcvRecord, OhlcvRecordDbn> Ohlcv1Min = new(
            DayFileFormats.Ohlcv1Min,
            (record, symbol) => record.Symbol = symbol,
            (client, request) => client.GetOhlcv1mAsync(request.Dataset, request.Symbols, request.StartUtc, request.EndUtc, request.CancellationToken));

        public static readonly CachedSchema<IOhlcvRecord, OhlcvRecordDbn> Ohlcv1Hour = new(
            DayFileFormats.Ohlcv1Hour,
            (record, symbol) => record.Symbol = symbol,
            (client, request) => client.GetOhlcv1hAsync(request.Dataset, request.Symbols, request.StartUtc, request.EndUtc, request.CancellationToken));

        public static readonly CachedSchema<IOhlcvRecord, OhlcvRecordDbn> Ohlcv1Day = new(
            DayFileFormats.Ohlcv1Day,
            (record, symbol) => record.Symbol = symbol,
            (client, request) => client.GetOhlcv1dAsync(request.Dataset, request.Symbols, request.StartUtc, request.EndUtc, request.CancellationToken));

        public static readonly CachedSchema<IStatisticsRecord, StatisticsRecordDbn> Statistics = new(
            DayFileFormats.Statistics,
            (record, symbol) => record.Symbol = symbol,
            (client, request) => client.GetStatisticsAsync(request.Dataset, request.Symbols, request.StartUtc, request.EndUtc, request.CancellationToken));

        public static readonly CachedSchema<ITbboRecord, TbboRecordDbn> Tbbo = new(
            DayFileFormats.Tbbo,
            (record, symbol) => record.Symbol = symbol,
            (client, request) => client.GetTbboAsync(request.Dataset, request.Symbols, request.StartUtc, request.EndUtc, request.CancellationToken));

        public static readonly CachedSchema<IImbalanceRecord, ImbalanceRecordDbn> Imbalance = new(
            DayFileFormats.Imbalance,
            (record, symbol) => record.Symbol = symbol,
            (client, request) => client.GetImbalanceAsync(request.Dataset, request.Symbols, request.StartUtc, request.EndUtc, request.CancellationToken));

        public static readonly CachedSchema<IStatusRecord, StatusRecordDbn> Status = new(
            DayFileFormats.Status,
            (record, symbol) => record.Symbol = symbol,
            (client, request) => client.GetStatusAsync(request.Dataset, request.Symbols, request.StartUtc, request.EndUtc, request.CancellationToken));

        /// <summary>
        /// MBO, downloaded a symbol-day per request straight into its day file, and served as a stream or gathered into an array; a batch file of it is spilled into a scratch file per
        /// symbol-day as it is read, then each written into its day file.
        /// </summary>
        public static readonly CachedSchema<IMboRecord, MboRecordDbn> Mbo = new(
            DayFileFormats.Mbo,
            (record, symbol) => record.Symbol = symbol,
            (client, request) => client.GetMboAsync(request.Dataset, request.Symbols, request.StartUtc, request.EndUtc, request.CancellationToken),
            (client, request) => client.StreamMboAsync(request.Dataset, request.Symbols.Single(), request.StartUtc, request.EndUtc, request.CancellationToken));

        private static readonly Dictionary<string, ICachedSchema> ByName = new ICachedSchema[]
        {
            Cbbo1Sec,
            Cbbo1Min,
            Bbo1Sec,
            Bbo1Min,
            Tcbbo,
            Trades,
            Ohlcv1Sec,
            Ohlcv1Min,
            Ohlcv1Hour,
            Ohlcv1Day,
            Statistics,
            Tbbo,
            Imbalance,
            Status,
            Mbo,
        }.ToDictionary(schema => schema.Name, StringComparer.Ordinal);

        /// <summary>
        /// Gets the names of the schemas served, e.g. <c>cbbo-1m</c>.
        /// </summary>
        public static IEnumerable<string> Names => ByName.Keys;

        /// <summary>
        /// Finds a schema served by its Databento name
        /// </summary>
        /// <returns><c>false</c> for a schema the cache does not hold</returns>
        public static bool TryGet(string name, out ICachedSchema schema)
        {
            return ByName.TryGetValue(name ?? string.Empty, out schema);
        }
    }
}
