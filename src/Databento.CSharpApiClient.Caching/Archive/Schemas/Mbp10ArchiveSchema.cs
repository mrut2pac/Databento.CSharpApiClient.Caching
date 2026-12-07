// Ignore Spelling: Mbp

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Databento.CSharpApiClient.Caching.Archive.Columns;
using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;

namespace Databento.CSharpApiClient.Caching.Archive.Schemas
{
    /// <summary>
    /// Archive columns of market-by-price records of the top ten levels (<c>mbp-10</c>): the event, then each level under Databento's names, <c>bid_px_00</c> to <c>ask_ct_09</c>.
    /// A record with fewer than ten levels, as a JSON record may come, is archived with the missing levels empty, as DBN writes an empty level: no prices, zero sizes and counts.
    /// </summary>
    internal sealed class Mbp10ArchiveSchema : ArchiveRecordSchema<IMbp10Record, Mbp10RecordDbn>
    {
        /// <summary>
        /// The levels a record holds
        /// </summary>
        internal const int LevelCount = 10;

        public Mbp10ArchiveSchema(RType recordType)
            : base(recordType, CreateColumns())
        {
        }

        internal override Mbp10RecordDbn CreateRecord(string rawSymbol)
        {
            return new Mbp10RecordDbn
            {
                Symbol = rawSymbol,
                Levels = Enumerable.Range(0, LevelCount).Select(_ => new Mbp1LevelDbn()).ToArray(),
            };
        }

        private static IEnumerable<ArchiveColumn<IMbp10Record, Mbp10RecordDbn>> CreateColumns()
        {
            return HeaderColumns(
                (record, value) => record.TsEventUtc = value ?? DateTime.MinValue,
                (record, value) => record.RecordType = value,
                (record, value) => record.PublisherId = value,
                (record, value) => record.InstrumentId = value).Concat(new[]
            {
                NullableValue<double>("price", record => record.Price, (record, value) => record.Price = value ?? double.NaN),
                Value<uint>("size", record => record.Size, (record, value) => record.Size = value),
                Value<byte>("action", record => (byte)record.Action, (record, value) => record.Action = (OrderBookAction)value),
                Value<byte>("side", record => (byte)record.Side, (record, value) => record.Side = (TradeAggressor)value),
                Value<byte>("flags", record => (byte)record.Flags, (record, value) => record.Flags = (MessageInfoBits)value),
                Value<byte>("depth", record => record.Depth, (record, value) => record.Depth = value),
                Timestamp("ts_recv", record => record.TsReceivedUtc, (record, value) => record.TsReceivedUtc = value ?? DateTime.MinValue),
                Value<int>("ts_in_delta", record => record.TsInDelta, (record, value) => record.TsInDelta = value),
                Value<uint>("sequence", record => record.Sequence, (record, value) => record.Sequence = value),
            }).Concat(Enumerable.Range(0, LevelCount).SelectMany(CreateLevelColumns));
        }

        /// <summary>
        /// Gets the six columns of one level, its number two digits in each name
        /// </summary>
        private static IEnumerable<ArchiveColumn<IMbp10Record, Mbp10RecordDbn>> CreateLevelColumns(int level)
        {
            string suffix = "_" + level.ToString("00", CultureInfo.InvariantCulture);
            return new[]
            {
                NullableValue<double>("bid_px" + suffix, record => LevelOrNull(record, level)?.BidPrice, (record, value) => record.Levels[level].BidPrice = value ?? double.NaN),
                NullableValue<double>("ask_px" + suffix, record => LevelOrNull(record, level)?.AskPrice, (record, value) => record.Levels[level].AskPrice = value ?? double.NaN),
                Value<uint>("bid_sz" + suffix, record => LevelOrNull(record, level)?.BidSize ?? 0, (record, value) => record.Levels[level].BidSize = value),
                Value<uint>("ask_sz" + suffix, record => LevelOrNull(record, level)?.AskSize ?? 0, (record, value) => record.Levels[level].AskSize = value),
                Value<uint>("bid_ct" + suffix, record => LevelOrNull(record, level)?.BidCount ?? 0, (record, value) => record.Levels[level].BidCount = value),
                Value<uint>("ask_ct" + suffix, record => LevelOrNull(record, level)?.AskCount ?? 0, (record, value) => record.Levels[level].AskCount = value),
            };
        }

        private static IBookLevel LevelOrNull(IMbp10Record record, int level)
        {
            return record.Levels != null && level < record.Levels.Count ? record.Levels[level] : null;
        }
    }
}
