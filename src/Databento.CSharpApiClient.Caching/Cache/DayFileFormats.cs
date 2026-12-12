// Ignore Spelling: Bbo Cbbo Tcbbo Tbbo Ohlcv Mbo Mbp

using Databento.CSharpApiClient.Caching.Archive.Schemas;
using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;

namespace Databento.CSharpApiClient.Caching.Cache
{
    /// <summary>
    /// The day file format of each schema the archive has columns for
    /// </summary>
    internal static class DayFileFormats
    {
        public static readonly DayFileFormat<ICbboRecord, CbboRecordDbn> Cbbo1Sec = Cbbo(Schema.ConsolidatedBBO1Sec, DbnSchema.Cbbo1S, RType.Cbbo1S);

        public static readonly DayFileFormat<ICbboRecord, CbboRecordDbn> Cbbo1Min = Cbbo(Schema.ConsolidatedBBO1Min, DbnSchema.Cbbo1M, RType.Cbbo1M);

        public static readonly DayFileFormat<IBboRecord, BboRecordDbn> Bbo1Sec = Bbo(Schema.Bbo1Sec, DbnSchema.Bbo1S, RType.Bbo1S);

        public static readonly DayFileFormat<IBboRecord, BboRecordDbn> Bbo1Min = Bbo(Schema.Bbo1Min, DbnSchema.Bbo1M, RType.Bbo1M);

        public static readonly DayFileFormat<ITcbboRecord, TcbboRecordDbn> Tcbbo = new(
            Schema.Tcbbo,
            DbnSchema.Tcbbo,
            new TcbboArchiveSchema(RType.Tcbbo),
            record => record.TsReceivedUtc ?? record.TsEventUtc,
            JsonRecordReader.ReadTcbboAsync,
            DbnReader.ReadTcbboAsync,
            DbnWriter.WriteTcbboAsync);

        public static readonly DayFileFormat<ITradeRecord, TradeRecordDbn> Trades = new(
            Schema.Trades,
            DbnSchema.Trades,
            new TradeArchiveSchema(RType.Mbp0),
            record => record.TsReceivedUtc ?? record.TsEventUtc,
            JsonRecordReader.ReadTradesAsync,
            DbnReader.ReadTradesAsync,
            DbnWriter.WriteTradesAsync);

        public static readonly DayFileFormat<IMboRecord, MboRecordDbn> Mbo = new(
            Schema.Mbo,
            DbnSchema.Mbo,
            new MboArchiveSchema(RType.Mbo),
            record => record.TsReceivedUtc ?? record.TsEventUtc,
            JsonRecordReader.ReadMboAsync,
            DbnReader.ReadMboAsync,
            DbnWriter.WriteMboAsync);

        public static readonly DayFileFormat<IMbp1Record, Mbp1RecordDbn> Mbp1 = new(
            Schema.Mbp1,
            DbnSchema.Mbp1,
            new Mbp1ArchiveSchema(RType.Mbp1),
            record => record.TsReceivedUtc ?? record.TsEventUtc,
            JsonRecordReader.ReadMbp1Async,
            DbnReader.ReadMbp1Async,
            DbnWriter.WriteMbp1Async);

        public static readonly DayFileFormat<IMbp10Record, Mbp10RecordDbn> Mbp10 = new(
            Schema.Mbp10,
            DbnSchema.Mbp10,
            new Mbp10ArchiveSchema(RType.Mbp10),
            record => record.TsReceivedUtc ?? record.TsEventUtc,
            JsonRecordReader.ReadMbp10Async,
            DbnReader.ReadMbp10Async,
            DbnWriter.WriteMbp10Async);

        public static readonly DayFileFormat<IOhlcvRecord, OhlcvRecordDbn> Ohlcv1Sec = Ohlcv(Schema.Ohlcv1Sec, DbnSchema.Ohlcv1S, RType.Ohlcv1S);

        public static readonly DayFileFormat<IOhlcvRecord, OhlcvRecordDbn> Ohlcv1Min = Ohlcv(Schema.Ohlcv1Min, DbnSchema.Ohlcv1M, RType.Ohlcv1M);

        public static readonly DayFileFormat<IOhlcvRecord, OhlcvRecordDbn> Ohlcv1Hour = Ohlcv(Schema.Ohlcv1Hour, DbnSchema.Ohlcv1H, RType.Ohlcv1H);

        public static readonly DayFileFormat<IOhlcvRecord, OhlcvRecordDbn> Ohlcv1Day = Ohlcv(Schema.Ohlcv1Day, DbnSchema.Ohlcv1D, RType.Ohlcv1D);

        public static readonly DayFileFormat<IOhlcvRecord, OhlcvRecordDbn> OhlcvEod = Ohlcv(Schema.OhlcvEod, DbnSchema.OhlcvEod, RType.OhlcvEod);

        public static readonly DayFileFormat<IStatisticsRecord, StatisticsRecordDbn> Statistics = new(
            Schema.Statistics,
            DbnSchema.Statistics,
            new StatisticsArchiveSchema(RType.Statistics),
            record => record.TsReceivedUtc ?? record.TsEventUtc,
            JsonRecordReader.ReadStatisticsAsync,
            DbnReader.ReadStatisticsAsync,
            DbnWriter.WriteStatisticsAsync);

        public static readonly DayFileFormat<ITbboRecord, TbboRecordDbn> Tbbo = new(
            Schema.Tbbo,
            DbnSchema.Tbbo,
            new TbboArchiveSchema(RType.Mbp1),
            record => record.TsReceivedUtc ?? record.TsEventUtc,
            JsonRecordReader.ReadTbboAsync,
            DbnReader.ReadTbboAsync,
            DbnWriter.WriteTbboAsync);

        public static readonly DayFileFormat<IImbalanceRecord, ImbalanceRecordDbn> Imbalance = new(
            Schema.Imbalance,
            DbnSchema.Imbalance,
            new ImbalanceArchiveSchema(RType.Imbalance),
            record => record.TsReceivedUtc ?? record.TsEventUtc,
            JsonRecordReader.ReadImbalanceAsync,
            DbnReader.ReadImbalanceAsync,
            DbnWriter.WriteImbalanceAsync);

        public static readonly DayFileFormat<IStatusRecord, StatusRecordDbn> Status = new(
            Schema.Status,
            DbnSchema.Status,
            new StatusArchiveSchema(RType.Status),
            record => record.TsReceivedUtc ?? record.TsEventUtc,
            JsonRecordReader.ReadStatusAsync,
            DbnReader.ReadStatusAsync,
            DbnWriter.WriteStatusAsync);

        private static DayFileFormat<ICbboRecord, CbboRecordDbn> Cbbo(string schema, DbnSchema dbnSchema, RType recordType)
        {
            return new DayFileFormat<ICbboRecord, CbboRecordDbn>(
                schema,
                dbnSchema,
                new CbboArchiveSchema(recordType),
                record => record.TsReceivedUtc ?? record.TsEventUtc,
                JsonRecordReader.ReadCbboAsync,
                DbnReader.ReadCbboAsync,
                DbnWriter.WriteCbboAsync);
        }

        private static DayFileFormat<IBboRecord, BboRecordDbn> Bbo(string schema, DbnSchema dbnSchema, RType recordType)
        {
            return new DayFileFormat<IBboRecord, BboRecordDbn>(
                schema,
                dbnSchema,
                new BboArchiveSchema(recordType),
                record => record.TsReceivedUtc ?? record.TsEventUtc,
                JsonRecordReader.ReadBboAsync,
                DbnReader.ReadBboAsync,
                DbnWriter.WriteBboAsync);
        }

        private static DayFileFormat<IOhlcvRecord, OhlcvRecordDbn> Ohlcv(string schema, DbnSchema dbnSchema, RType recordType)
        {
            return new DayFileFormat<IOhlcvRecord, OhlcvRecordDbn>(
                schema,
                dbnSchema,
                new OhlcvArchiveSchema(recordType),
                record => record.TsEventUtc,
                JsonRecordReader.ReadOhlcvAsync,
                DbnReader.ReadOhlcvAsync,
                DbnWriter.WriteOhlcvAsync);
        }
    }
}
