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
