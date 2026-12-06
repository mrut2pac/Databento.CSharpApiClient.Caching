// Ignore Spelling: Mbp

using System;
using System.Collections.Generic;
using System.Linq;

using Databento.CSharpApiClient.Caching.Archive.Columns;
using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;

namespace Databento.CSharpApiClient.Caching.Archive.Schemas
{
    /// <summary>
    /// Archive columns of market-by-price records of the top level (<c>mbp-1</c>): the event, then the top level under Databento's names, <c>bid_px_00</c> to <c>ask_ct_00</c>
    /// </summary>
    internal sealed class Mbp1ArchiveSchema : ArchiveRecordSchema<IMbp1Record, Mbp1RecordDbn>
    {
        public Mbp1ArchiveSchema(RType recordType)
            : base(recordType, CreateColumns())
        {
        }

        internal override Mbp1RecordDbn CreateRecord(string rawSymbol)
        {
            return new Mbp1RecordDbn
            {
                Symbol = rawSymbol,
            };
        }

        private static IEnumerable<ArchiveColumn<IMbp1Record, Mbp1RecordDbn>> CreateColumns()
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
                NullableValue<double>("bid_px_00", record => record.BidPrice, (record, value) => record.BidPrice = value ?? double.NaN),
                NullableValue<double>("ask_px_00", record => record.AskPrice, (record, value) => record.AskPrice = value ?? double.NaN),
                Value<uint>("bid_sz_00", record => record.BidSize, (record, value) => record.BidSize = value),
                Value<uint>("ask_sz_00", record => record.AskSize, (record, value) => record.AskSize = value),
                Value<uint>("bid_ct_00", record => record.BidCount, (record, value) => record.BidCount = value),
                Value<uint>("ask_ct_00", record => record.AskCount, (record, value) => record.AskCount = value),
            });
        }
    }
}
