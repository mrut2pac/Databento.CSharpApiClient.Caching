// Ignore Spelling: Tbbo

using System;
using System.Collections.Generic;
using System.Linq;

using Databento.CSharpApiClient.Caching.Archive.Columns;
using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;

namespace Databento.CSharpApiClient.Caching.Archive.Schemas
{
    /// <summary>
    /// Archive columns of trades with the venue's best bid and offer just before each (<c>tbbo</c>): the trade, then the level under Databento's names, <c>bid_px_00</c> to <c>ask_ct_00</c>.
    /// Databento sends them with MBP-1's record type, <c>0x01</c>, the layout they share.
    /// </summary>
    internal sealed class TbboArchiveSchema : ArchiveRecordSchema<ITbboRecord, TbboRecordDbn>
    {
        public TbboArchiveSchema(RType recordType)
            : base(recordType, CreateColumns())
        {
        }

        internal override TbboRecordDbn CreateRecord(string rawSymbol)
        {
            return new TbboRecordDbn
            {
                Symbol = rawSymbol,
                Level = new Mbp1LevelDbn(),
            };
        }

        private static IEnumerable<ArchiveColumn<ITbboRecord, TbboRecordDbn>> CreateColumns()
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
                NullableValue<double>("bid_px_00", record => record.BidPrice, (record, value) => record.Level.BidPrice = value ?? double.NaN),
                NullableValue<double>("ask_px_00", record => record.AskPrice, (record, value) => record.Level.AskPrice = value ?? double.NaN),
                Value<uint>("bid_sz_00", record => record.BidSize, (record, value) => record.Level.BidSize = value),
                Value<uint>("ask_sz_00", record => record.AskSize, (record, value) => record.Level.AskSize = value),
                Value<uint>("bid_ct_00", record => record.BidCount, (record, value) => record.Level.BidCount = value),
                Value<uint>("ask_ct_00", record => record.AskCount, (record, value) => record.Level.AskCount = value),
            });
        }
    }
}
