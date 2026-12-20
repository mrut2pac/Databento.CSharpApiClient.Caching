using System.IO;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.Benchmarks.UnitTests
{
    [TestClass]
    public sealed class BenchmarkSettingsTests
    {
        [TestMethod]
        public void Read_SourceCacheAlone_IsARealCacheRunWithItsReferenceFolder()
        {
            BenchmarkSettings settings = ReadJson("""{ "WorkFolder": "w", "SourceCache": "s" }""");

            Assert.IsTrue(settings.IsRealCache);
            Assert.AreEqual(Path.Combine("w", "reference"), settings.ReferenceRoot);
        }

        [TestMethod]
        public void Read_SourceCacheWithInstruments_Throws()
        {
            Assert.ThrowsException<InvalidDataException>(() => ReadJson("""{ "WorkFolder": "w", "SourceCache": "s", "Instruments": [ { "Root": "SPY", "Kind": "Option" } ] }"""));
        }

        [TestMethod]
        public void Read_SourceCacheWithDates_Throws()
        {
            Assert.ThrowsException<InvalidDataException>(() => ReadJson("""{ "WorkFolder": "w", "SourceCache": "s", "StartDate": "2026-01-02", "EndDate": "2026-01-30" }"""));
        }

        [TestMethod]
        [DataRow("w", "w")]
        [DataRow("w", "w/source")]
        [DataRow("w/work", "w")]
        [DataRow("w", "W/")]
        public void Read_SourceCacheAndWorkFolderOverlap_Throws(string workFolder, string sourceCache)
        {
            if(sourceCache == "W/" && !System.OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("Only Windows paths are case-insensitive.");
            }

            Assert.ThrowsException<InvalidDataException>(() => ReadJson(Invariant($$"""{ "WorkFolder": "{{workFolder}}", "SourceCache": "{{sourceCache}}" }""")));
        }

        [TestMethod]
        public void Read_SourceBesideTheWorkFolderWithACommonPrefix_IsAccepted()
        {
            BenchmarkSettings settings = ReadJson("""{ "WorkFolder": "bench", "SourceCache": "bench-source" }""");

            Assert.IsTrue(settings.IsRealCache);
        }

        [TestMethod]
        public void Read_NoTransportSettings_MeasuresAThousandResponsesAShapeAtLevels3_9And19()
        {
            BenchmarkSettings settings = ReadJson("""{ "WorkFolder": "w", "SourceCache": "s" }""");

            Assert.AreEqual(1000, settings.TransportResponses);
            CollectionAssert.AreEqual(new[] { 3, 9, 19 }, settings.TransportLevels);
        }

        [TestMethod]
        [DataRow("""{ "WorkFolder": "w", "SourceCache": "s", "TransportResponses": 0 }""")]
        [DataRow("""{ "WorkFolder": "w", "SourceCache": "s", "TransportLevels": [] }""")]
        [DataRow("""{ "WorkFolder": "w", "SourceCache": "s", "TransportLevels": [ 9, 19 ] }""")]
        [DataRow("""{ "WorkFolder": "w", "SourceCache": "s", "TransportLevels": [ 3, 20 ] }""")]
        [DataRow("""{ "WorkFolder": "w", "SourceCache": "s", "TransportLevels": [ 0, 3 ] }""")]
        [DataRow("""{ "WorkFolder": "w", "SourceCache": "s", "TransportLevels": [ 3, 3 ] }""")]
        public void Read_TransportSettingsOutOfRange_Throws(string json)
        {
            // every table compares with zstd level 3, so the levels must hold it
            Assert.ThrowsException<InvalidDataException>(() => ReadJson(json));
        }

        [TestMethod]
        public void Read_SyntheticWithoutDates_StillThrows()
        {
            Assert.ThrowsException<InvalidDataException>(() => ReadJson("""{ "WorkFolder": "w", "Instruments": [ { "Root": "SPY", "Kind": "Option" } ] }"""));
        }

        [TestMethod]
        public void Read_NoOrderBookQueries_ReadsTwoHundredHoursAPass()
        {
            BenchmarkSettings settings = ReadJson("""{ "WorkFolder": "w", "SourceCache": "s" }""");

            Assert.AreEqual(200, settings.OrderBookQueries);
        }

        [TestMethod]
        public void Read_OrderBookQueriesBelowOne_Throws()
        {
            Assert.ThrowsException<InvalidDataException>(() => ReadJson("""{ "WorkFolder": "w", "SourceCache": "s", "OrderBookQueries": 0 }"""));
        }

        [TestMethod]
        public void Read_FutureMboOfMoreRecordsThanMinutesInTheDay_IsAccepted()
        {
            // an order-book day spreads its records over the day, not one a minute
            BenchmarkSettings settings = ReadJson(Synthetic("""{ "Root": "ES", "Kind": "FutureMbo", "RecordsPerDay": 100000, "FirstMinuteUtc": 60 }"""));

            Assert.AreEqual(InstrumentKind.FutureMbo, settings.Instruments[0].Kind);
            Assert.AreEqual(1, settings.Instruments[0].ContractsPerDay);
        }

        [TestMethod]
        [DataRow(1440, 1000)]
        [DataRow(-1, 1000)]
        [DataRow(0, 0)]
        public void Read_FutureMboStartingOutsideTheDayOrWithNoRecords_Throws(int firstMinuteUtc, int recordsPerDay)
        {
            string instrument = Invariant($$"""{ "Root": "ES", "Kind": "FutureMbo", "RecordsPerDay": {{recordsPerDay}}, "FirstMinuteUtc": {{firstMinuteUtc}} }""");

            Assert.ThrowsException<InvalidDataException>(() => ReadJson(Synthetic(instrument)));
        }

        [TestMethod]
        public void Read_FutureOfMoreRecordsThanMinutesInTheDay_StillThrows()
        {
            Assert.ThrowsException<InvalidDataException>(() => ReadJson(Synthetic("""{ "Root": "ES", "Kind": "Future", "RecordsPerDay": 1441, "FirstMinuteUtc": 0 }""")));
        }

        private static string Synthetic(string instrument)
        {
            return Invariant($$"""{ "WorkFolder": "w", "StartDate": "2026-10-12", "EndDate": "2026-10-16", "Instruments": [ {{instrument}} ] }""");
        }

        private static BenchmarkSettings ReadJson(string json)
        {
            string path = Path.GetTempFileName();
            try
            {
                File.WriteAllText(path, json);
                return BenchmarkSettings.Read(path);
            }
            finally
            {
                File.Delete(path);
            }
        }
    }
}
