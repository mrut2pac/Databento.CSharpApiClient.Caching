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
