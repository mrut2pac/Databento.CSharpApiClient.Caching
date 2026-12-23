using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests
{
    [TestClass]
    public class OptionsCloneTests
    {
        [TestMethod]
        public void Clone_CompactorOptions_KeepsItsOwnListsAndSettings()
        {
            Dictionary<string, DbnBlockEncodingChoice> encodings = new() { [CacheFixture.Cbbo] = DbnBlockEncodingChoice.ZstdOnly };
            IArchiveDayCheck[] dayChecks = { null };
            ArchiveCompactorOptions options = new() { CacheRoot = "root", MaxParallelGroups = 3, DbnBlockEncodingBySchema = encodings, DayChecks = dayChecks };

            ArchiveCompactorOptions clone = options.Clone();
            encodings.Clear();
            options.CacheRoot = "changed";

            Assert.AreEqual("root", clone.CacheRoot);
            Assert.AreEqual(3, clone.MaxParallelGroups);
            Assert.AreEqual(CacheFixture.Cbbo, clone.DbnBlockEncodingBySchema.Keys.Single());
            Assert.AreNotSame(dayChecks, clone.DayChecks);
            Assert.AreEqual(1, clone.DayChecks.Count);
        }

        [TestMethod]
        public void Clone_ExportOptions_KeepsItsOwnListsAndSettings()
        {
            string[] datasets = { "a" };
            string[] schemas = { "b" };
            string[] groups = { "c" };
            CacheExportOptions options = new() { Label = "label", Datasets = datasets, Schemas = schemas, Groups = groups };

            CacheExportOptions clone = options.Clone();
            datasets[0] = schemas[0] = groups[0] = options.Label = "changed";

            Assert.AreEqual("label", clone.Label);
            Assert.AreEqual("a", clone.Datasets.Single());
            Assert.AreEqual("b", clone.Schemas.Single());
            Assert.AreEqual("c", clone.Groups.Single());
        }

        [TestMethod]
        public void Clone_OptionsWithNullLists_KeepsThemNull()
        {
            Assert.IsNull(new ArchiveCompactorOptions { DbnBlockEncodingBySchema = null }.Clone().DbnBlockEncodingBySchema);
            Assert.IsNull(new ArchiveCompactorOptions { DayChecks = null }.Clone().DayChecks);
            Assert.IsNull(new CacheExportOptions { Datasets = null }.Clone().Datasets);
            Assert.IsNull(new CacheExportOptions { Schemas = null }.Clone().Schemas);
            Assert.IsNull(new CacheExportOptions { Groups = null }.Clone().Groups);
        }
    }
}
