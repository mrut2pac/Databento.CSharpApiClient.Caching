// Ignore Spelling: Mbo

using System;
using System.Collections.Generic;
using System.Linq;

using Databento.CSharpApiClient.Caching.Archive.Columns;
using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;

namespace Databento.CSharpApiClient.Caching.Archive.Schemas
{
    /// <summary>
    /// Archive columns of market-by-order records (<c>mbo</c>): one order book event for one order, the columns in the order DBN lays the fields out
    /// </summary>
    internal sealed class MboArchiveSchema : ArchiveRecordSchema<IMboRecord, MboRecordDbn>
    {
        public MboArchiveSchema(RType recordType)
            : base(recordType, CreateColumns())
        {
        }

        internal override MboRecordDbn CreateRecord(string rawSymbol)
        {
            return new MboRecordDbn
            {
                Symbol = rawSymbol,
            };
        }

        private static IEnumerable<ArchiveColumn<IMboRecord, MboRecordDbn>> CreateColumns()
        {
            return HeaderColumns(
                (record, value) => record.TsEventUtc = value ?? DateTime.MinValue,
                (record, value) => record.RecordType = value,
                (record, value) => record.PublisherId = value,
                (record, value) => record.InstrumentId = value).Concat(new[]
            {
                Value<ulong>("order_id", record => record.OrderId, (record, value) => record.OrderId = value),
                NullableValue<double>("price", record => record.Price, (record, value) => record.Price = value ?? double.NaN),
                Value<uint>("size", record => record.Size, (record, value) => record.Size = value),
                Value<byte>("flags", record => (byte)record.Flags, (record, value) => record.Flags = (MessageInfoBits)value),
                Value<ushort>("channel_id", record => record.ChannelId, (record, value) => record.ChannelId = value),
                Value<byte>("action", record => (byte)record.Action, (record, value) => record.Action = (OrderBookAction)value),
                Value<byte>("side", record => (byte)record.Side, (record, value) => record.Side = (TradeAggressor)value),
                Timestamp("ts_recv", record => record.TsReceivedUtc, (record, value) => record.TsReceivedUtc = value ?? DateTime.MinValue),
                Value<int>("ts_in_delta", record => record.TsInDelta, (record, value) => record.TsInDelta = value),
                Value<uint>("sequence", record => record.Sequence, (record, value) => record.Sequence = value),
            });
        }
    }
}
