// Ignore Spelling: Cbbo

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.Caching.Compaction;
using Databento.CSharpApiClient.Caching.Export;
using Databento.CSharpApiClient.DataModel;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests.Export
{
    /// <summary>
    /// The snapshot an export starts from: each group-month in its range, with its day files and its current archive version as listed
    /// </summary>
    [TestClass]
    public class ExportListingTests
    {
        private const string Call = "SPXW  261016C06600000";

        private const string Put = "SPXW  261016P06600000";

        private const string SpyCall = "SPY   261016C00600000";

        private static readonly DateTime October15 = new(2026, 10, 15);

        private static readonly DateTime October16 = new(2026, 10, 16);

        private static readonly DateTime November2 = new(2026, 11, 2);

        private static readonly DateTime BuiltUtc = new(2026, 11, 19, 2, 15, 30, DateTimeKind.Utc);

        private CacheFixture cache;

        [TestInitialize]
        public void TestInitialize()
        {
            this.cache = new CacheFixture();
        }

        [TestCleanup]
        public void TestCleanup()
        {
            this.cache.Dispose();
        }

        [TestMethod]
        public void ListGroupMonths_DayFilesAndArchive_OneGroupMonthWithBoth()
        {
            string dayFile = this.cache.SaveCbbo(Call, October15, 6600.5);
            string fullFile = this.cache.WriteCbboFile(BuiltUtc, 0, CacheFixture.CbboDay(Put, 2));

            ExportGroupMonth groupMonth = this.List().Single();

            Assert.AreEqual(CacheFixture.Opra, groupMonth.Dataset);
            Assert.AreEqual(CacheFixture.Cbbo, groupMonth.Schema);
            Assert.AreEqual("SPXW.OPT", groupMonth.Group);
            Assert.AreEqual(2026, groupMonth.Year);
            Assert.AreEqual(10, groupMonth.Month);
            Assert.AreEqual(CacheFixture.Cbbo, groupMonth.Handler.Schema);
            CollectionAssert.AreEqual(new[] { dayFile }, groupMonth.DayFiles.Select(found => found.FilePath).ToArray());
            CollectionAssert.AreEqual(new[] { fullFile }, groupMonth.VersionFiles.Select(listed => listed.FilePath).ToArray());
            Assert.AreEqual(ArchiveFormat.Parquet, groupMonth.VersionFormat);
            Assert.AreEqual(new DateOnly(2026, 10, 1), groupMonth.FirstDay);
            Assert.AreEqual(new DateOnly(2026, 10, 31), groupMonth.LastDay);
        }

        [TestMethod]
        public void ListGroupMonths_DayFilesOnly_NoVersion()
        {
            this.cache.SaveCbbo(Call, October15, 6600.5);

            ExportGroupMonth groupMonth = this.List().Single();

            Assert.AreEqual(0, groupMonth.VersionFiles.Count);
            Assert.IsNull(groupMonth.VersionFormat);
        }

        [TestMethod]
        public void ListGroupMonths_LegacyDayFileWithADayFile_TheDayFileSupersedesIt()
        {
            string legacy = this.cache.SaveLegacyCbbo(Call, October16, 6600.5);
            string dayFile = this.cache.SaveCbbo(Call, October16, 6601.5);

            FoundDayFile found = this.List().Single().DayFiles.Single();

            Assert.AreEqual(dayFile, found.FilePath);
            Assert.AreEqual(legacy, found.Superseded.FilePath);
        }

        [TestMethod]
        public void ListGroupMonths_FullAndDelta_VersionFilesAreFullThenDelta()
        {
            string fullFile = this.cache.WriteCbboFile(BuiltUtc, 0, CacheFixture.CbboDay(Call, 2));
            string delta = this.cache.WriteCbboFile(BuiltUtc, 1, CacheFixture.CbboDay(Put, 1));

            CollectionAssert.AreEqual(new[] { fullFile, delta }, this.List().Single().VersionFiles.Select(listed => listed.FilePath).ToArray());
        }

        [TestMethod]
        public void ListGroupMonths_OlderGenerationVersionAndTemporaryFile_NotListed()
        {
            this.cache.WriteCbboFile(BuiltUtc.AddDays(-1), 0, CacheFixture.CbboDay(Call, 2));
            string fullFile = this.cache.WriteCbboFile(BuiltUtc, 0, CacheFixture.CbboDay(Call, 2));
            this.cache.WriteCbboFile(BuiltUtc, 1, CacheFixture.CbboDay(Put, 1));
            string delta = this.cache.WriteCbboFile(BuiltUtc, 2, CacheFixture.CbboDay(Put, 1));
            File.WriteAllBytes(Path.Combine(this.cache.CbboDirectory, ArchiveFileName.GetTemporaryFileName(Path.GetFileName(fullFile))), new byte[] { 1 });

            CollectionAssert.AreEqual(new[] { fullFile, delta }, this.List().Single().VersionFiles.Select(listed => listed.FilePath).ToArray());
        }

        [TestMethod]
        public void ListGroupMonths_FiltersByDatasetSchemaAndGroup()
        {
            this.cache.SaveCbbo(Call, October15, 6600.5);
            this.cache.SaveCbbo(SpyCall, October15, 600.5);

            Assert.AreEqual(2, this.List().Count);
            Assert.AreEqual(2, this.List(options => options.Datasets = new[] { CacheFixture.Opra }).Count);
            Assert.AreEqual(0, this.List(options => options.Datasets = new[] { "XNAS.ITCH" }).Count);
            Assert.AreEqual(2, this.List(options => options.Schemas = new[] { CacheFixture.Cbbo }).Count);
            Assert.AreEqual(0, this.List(options => options.Schemas = new[] { Schema.Tcbbo }).Count);
            CollectionAssert.AreEqual(new[] { "SPY.OPT" }, this.List(options => options.Groups = new[] { "SPY.OPT" }).Select(groupMonth => groupMonth.Group).ToArray());
            Assert.AreEqual(0, this.List(options => options.Groups = new[] { "spy.opt" }).Count, "names match exactly, as the cache writes them");
        }

        [TestMethod]
        public void ListGroupMonths_InGroupOrder()
        {
            this.cache.SaveCbbo(SpyCall, October15, 600.5);
            this.cache.SaveCbbo(Call, October15, 6600.5);

            CollectionAssert.AreEqual(new[] { "SPXW.OPT", "SPY.OPT" }, this.List().Select(groupMonth => groupMonth.Group).ToArray());
        }

        [TestMethod]
        public void ListGroupMonths_RangeClipsDaysAndMonths()
        {
            this.cache.SaveCbbo(Call, October15, 6600.5);
            string october16 = this.cache.SaveCbbo(Call, October16, 6600.5);
            this.cache.SaveCbbo(Call, November2, 6600.5);

            ExportGroupMonth groupMonth = this.List(options =>
            {
                options.FirstDay = new DateOnly(2026, 10, 16);
                options.LastDay = new DateOnly(2026, 10, 31);
            }).Single();

            Assert.AreEqual(10, groupMonth.Month);
            CollectionAssert.AreEqual(new[] { october16 }, groupMonth.DayFiles.Select(found => found.FilePath).ToArray());
            Assert.AreEqual(new DateOnly(2026, 10, 16), groupMonth.FirstDay);
            Assert.AreEqual(new DateOnly(2026, 10, 31), groupMonth.LastDay);
        }

        [TestMethod]
        public void ListGroupMonths_ArchiveOnlyMonthOutsideTheRange_NotListed()
        {
            this.cache.WriteCbboFile(BuiltUtc, 0, CacheFixture.CbboDay(Call, 2));

            Assert.AreEqual(0, this.List(options => options.FirstDay = new DateOnly(2026, 11, 1)).Count);
        }

        [TestMethod]
        public void ListGroupMonths_RecordsLengthAndWriteTime_UnchangedUntilTheFileChanges()
        {
            string fullFile = this.cache.WriteCbboFile(BuiltUtc, 0, CacheFixture.CbboDay(Call, 2));
            ListedFile listed = this.List().Single().VersionFiles.Single();

            Assert.AreEqual(new FileInfo(fullFile).Length, listed.Length);
            Assert.AreEqual(File.GetLastWriteTimeUtc(fullFile), listed.LastWriteUtc);
            Assert.IsTrue(listed.IsUnchanged());

            File.AppendAllText(fullFile, "x");
            Assert.IsFalse(listed.IsUnchanged(), "changed");

            File.Delete(fullFile);
            Assert.IsFalse(listed.IsUnchanged(), "gone");
        }

        private List<ExportGroupMonth> List(Action<CacheExportOptions> configure = null)
        {
            CacheExportOptions options = new()
            {
                CacheRoot = this.cache.Root,
                ParentDirectory = this.cache.Folder,
            };
            configure?.Invoke(options);

            return ExportListing.ListGroupMonths(options, CacheMetadata.UtcCutoff).ToList();
        }
    }
}
