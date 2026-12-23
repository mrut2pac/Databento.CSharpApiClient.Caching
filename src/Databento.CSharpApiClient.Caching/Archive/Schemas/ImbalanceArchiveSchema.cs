using System;
using System.Collections.Generic;
using System.Linq;

using Databento.CSharpApiClient.Caching.Archive.Columns;
using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;

namespace Databento.CSharpApiClient.Caching.Archive.Schemas
{
    /// <summary>
    /// Archive columns of auction imbalances (<c>imbalance</c>), under Databento's names in DBN order. A venue's character code is the one ASCII byte DBN keeps it in, so a JSON record's
    /// code outside ASCII is refused, and a code the venue does not set reads back as <c>'\0'</c>. A record read from a Parquet file leaves the obsolete <c>AuctionTimeUtc</c> unset;
    /// <c>AuctionTime</c> holds the time.
    /// </summary>
    internal sealed class ImbalanceArchiveSchema : ArchiveRecordSchema<IImbalanceRecord, ImbalanceRecordDbn>
    {
        /// <summary>
        /// The largest code DBN writes: the last ASCII character
        /// </summary>
        private const char MaxAsciiCode = (char)0x7F;

        public ImbalanceArchiveSchema(RType recordType)
            : base(recordType, CreateColumns())
        {
        }

        internal override ImbalanceRecordDbn CreateRecord(string rawSymbol)
        {
            return new ImbalanceRecordDbn
            {
                Symbol = rawSymbol,
            };
        }

        private static IEnumerable<ArchiveColumn<IImbalanceRecord, ImbalanceRecordDbn>> CreateColumns()
        {
            return HeaderColumns(
                (record, value) => record.TsEventUtc = value ?? DateTime.MinValue,
                (record, value) => record.RecordType = value,
                (record, value) => record.PublisherId = value,
                (record, value) => record.InstrumentId = value).Concat(new[]
            {
                Timestamp("ts_recv", record => record.TsReceivedUtc, (record, value) => record.TsReceivedUtc = value ?? DateTime.MinValue),
                NullableValue<double>("ref_price", record => record.RefPrice, (record, value) => record.RefPrice = value ?? double.NaN),
                Timestamp("auction_time", record => record.AuctionTime, (record, value) => record.AuctionTime = value),
                NullableValue<double>("cont_book_clr_price", record => record.ContinuousBookClearingPrice, (record, value) => record.ContinuousBookClearingPrice = value ?? double.NaN),
                NullableValue<double>("auct_interest_clr_price", record => record.AuctionInterestClearingPrice, (record, value) => record.AuctionInterestClearingPrice = value ?? double.NaN),
                NullableValue<double>("ssr_filling_price", record => record.SsrFillingPrice, (record, value) => record.SsrFillingPrice = value ?? double.NaN),
                NullableValue<double>("ind_match_price", record => record.IndicativeMatchPrice, (record, value) => record.IndicativeMatchPrice = value ?? double.NaN),
                NullableValue<double>("upper_collar", record => record.UpperCollar, (record, value) => record.UpperCollar = value ?? double.NaN),
                NullableValue<double>("lower_collar", record => record.LowerCollar, (record, value) => record.LowerCollar = value ?? double.NaN),
                Value<uint>("paired_qty", record => record.PairedQty, (record, value) => record.PairedQty = value),
                Value<uint>("total_imbalance_qty", record => record.TotalImbalanceQty, (record, value) => record.TotalImbalanceQty = value),
                Value<uint>("market_imbalance_qty", record => record.MarketImbalanceQty, (record, value) => record.MarketImbalanceQty = value),
                Value<uint>("unpaired_qty", record => record.UnpairedQty, (record, value) => record.UnpairedQty = value),
                Value<byte>("auction_type", record => ToAsciiByte(record.AuctionType), (record, value) => record.AuctionType = (char)value),
                Value<byte>("side", record => ToAsciiByte(record.Side), (record, value) => record.Side = (char)value),
                Value<byte>("auction_status", record => record.AuctionStatus, (record, value) => record.AuctionStatus = value),
                Value<byte>("freeze_status", record => record.FreezeStatus, (record, value) => record.FreezeStatus = value),
                Value<byte>("num_extensions", record => record.NumExtensions, (record, value) => record.NumExtensions = value),
                Value<byte>("unpaired_side", record => ToAsciiByte(record.UnpairedSide), (record, value) => record.UnpairedSide = (char)value),
                Value<byte>("significant_imbalance", record => ToAsciiByte(record.SignificantImbalance), (record, value) => record.SignificantImbalance = (char)value),
            });
        }

        /// <summary>
        /// Gets a venue's code as the byte DBN writes it, which must be ASCII
        /// </summary>
        /// <exception cref="OverflowException">The code is not ASCII, so the record cannot be written as DBN</exception>
        private static byte ToAsciiByte(char code)
        {
            return code <= MaxAsciiCode ? (byte)code : throw new OverflowException(Invariant($"The code U+{(int)code:X4} is not ASCII."));
        }
    }
}
