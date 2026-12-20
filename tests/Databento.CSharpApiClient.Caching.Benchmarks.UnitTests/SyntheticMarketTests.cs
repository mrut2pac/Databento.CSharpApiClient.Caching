// Ignore Spelling: Mbo

using System;
using System.IO;
using System.Linq;

using Databento.CSharpApiClient.DataModel;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.Benchmarks.UnitTests
{
    [TestClass]
    public sealed class SyntheticMarketTests
    {
        private static readonly DateTime Day = new(2026, 10, 16, 0, 0, 0, DateTimeKind.Utc);

        [TestMethod]
        public void GetDatasetAndSchema_FutureMbo_AreGlobexMbo()
        {
            InstrumentSettings instrument = new() { Root = "ES", Kind = InstrumentKind.FutureMbo };

            Assert.AreEqual(Datasets.GlbxMdp3, SyntheticMarket.GetDataset(instrument));
            Assert.AreEqual(Schema.Mbo, SyntheticMarket.GetSchema(instrument));
        }

        [TestMethod]
        public void ListContracts_FutureMbo_ListsTheNextQuarterlyMonthsAsAFutureDoes()
        {
            SyntheticMarket market = Market(out InstrumentSettings mbo, 1000, 60, expirations: 2);

            CollectionAssert.AreEqual(new[] { "ESZ6", "ESH7" }, market.ListContracts(mbo, Day).Select(contract => contract.Symbol).ToArray());
        }

        [TestMethod]
        public void CreateRecords_FutureMbo_SpreadsRecordsPerDayFromTheFirstMinuteToTheDaysEnd_InTimeOrder()
        {
            SyntheticMarket market = Market(out InstrumentSettings mbo, 5000, 60);
            SyntheticContract contract = market.ListContracts(mbo, Day)[0];

            IMboRecord[] records = market.CreateRecords(contract, Day).Cast<IMboRecord>().ToArray();

            Assert.AreEqual(5000, records.Length);
            Assert.AreEqual(Day.AddMinutes(60), records[0].TsEventUtc);
            Assert.IsTrue(records[^1].TsEventUtc < Day.AddDays(1) && records[^1].TsEventUtc > Day.AddHours(23.9), Invariant($"{records[^1].TsEventUtc:o}"));
            for(int index = 1; index < records.Length; ++index)
            {
                Assert.IsTrue(records[index].TsReceivedUtc > records[index - 1].TsReceivedUtc, Invariant($"record {index}"));
                Assert.IsTrue(records[index].TsReceivedUtc >= records[index].TsEventUtc, Invariant($"record {index}"));
            }

            Assert.IsTrue(records.All(record => record.RecordType == RType.Mbo && record.Price > 0 && record.Size > 0));
            Assert.IsTrue(records.Select(record => record.Action).Distinct().Count() >= 3, "adds, cancels and trades, as a book's day has");
            Assert.IsTrue(records.Select(record => record.Side).Distinct().Count() >= 2, "both sides of the book");
        }

        [TestMethod]
        public void CreateRecords_FutureMbo_SameSettings_SameRecords()
        {
            SyntheticMarket market = Market(out InstrumentSettings mbo, 500, 0);
            SyntheticContract contract = market.ListContracts(mbo, Day)[0];

            IMboRecord[] first = market.CreateRecords(contract, Day).Cast<IMboRecord>().ToArray();
            IMboRecord[] again = Market(out _, 500, 0).CreateRecords(contract, Day).Cast<IMboRecord>().ToArray();

            CollectionAssert.AreEqual(first.Select(Describe).ToArray(), again.Select(Describe).ToArray());
        }

        private static string Describe(IMboRecord record)
        {
            return Invariant($"{record.TsReceivedUtc:o} {record.Action} {record.Side} {record.Price} {record.Size} {record.OrderId} {record.Sequence}");
        }

        private static SyntheticMarket Market(out InstrumentSettings mbo, int recordsPerDay, int firstMinuteUtc, int expirations = 1)
        {
            string path = Path.GetTempFileName();
            try
            {
                File.WriteAllText(path, Invariant($$"""
                    { "WorkFolder": "w", "StartDate": "2026-10-12", "EndDate": "2026-10-16", "Seed": 5,
                      "Instruments": [
                        { "Root": "ES", "Kind": "FutureMbo", "Price": 6000, "Expirations": {{expirations}}, "RecordsPerDay": {{recordsPerDay}}, "FirstMinuteUtc": {{firstMinuteUtc}} } ] }
                    """));
                BenchmarkSettings settings = BenchmarkSettings.Read(path);
                mbo = settings.Instruments[0];
                return new SyntheticMarket(settings);
            }
            finally
            {
                File.Delete(path);
            }
        }
    }
}
