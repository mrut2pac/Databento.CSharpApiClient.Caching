using System;
using System.Collections.Generic;
using System.Linq;

using Databento.CSharpApiClient.Caching.Archive.Columns;
using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;

namespace Databento.CSharpApiClient.Caching.Archive.Schemas
{
    /// <summary>
    /// Archive columns of trading status changes (<c>status</c>), under Databento's names in DBN order. The three flags are kept as the record reads them, so one DBN sent as not available
    /// (<c>'~'</c>) is <c>false</c>, as it is in the day file.
    /// </summary>
    internal sealed class StatusArchiveSchema : ArchiveRecordSchema<IStatusRecord, StatusRecordDbn>
    {
        public StatusArchiveSchema(RType recordType)
            : base(recordType, CreateColumns())
        {
        }

        internal override StatusRecordDbn CreateRecord(string rawSymbol)
        {
            return new StatusRecordDbn
            {
                Symbol = rawSymbol,
            };
        }

        private static IEnumerable<ArchiveColumn<IStatusRecord, StatusRecordDbn>> CreateColumns()
        {
            return HeaderColumns(
                (record, value) => record.TsEventUtc = value ?? DateTime.MinValue,
                (record, value) => record.RecordType = value,
                (record, value) => record.PublisherId = value,
                (record, value) => record.InstrumentId = value).Concat(new[]
            {
                Timestamp("ts_recv", record => record.TsReceivedUtc, (record, value) => record.TsReceivedUtc = value ?? DateTime.MinValue),
                Value<ushort>("action", record => record.Action, (record, value) => record.Action = value),
                Value<ushort>("reason", record => record.Reason, (record, value) => record.Reason = value),
                Value<ushort>("trading_event", record => record.TradingEvent, (record, value) => record.TradingEvent = value),
                Value<bool>("is_trading", record => record.IsTrading, (record, value) => record.IsTrading = value),
                Value<bool>("is_quoting", record => record.IsQuoting, (record, value) => record.IsQuoting = value),
                Value<bool>("is_short_sell_restricted", record => record.IsShortSellRestricted, (record, value) => record.IsShortSellRestricted = value),
            });
        }
    }
}
