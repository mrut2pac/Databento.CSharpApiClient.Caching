// Ignore Spelling: Cbbo

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.Caching.UnitTests.Archive;
using Databento.CSharpApiClient.Caching.UnitTests.Verify;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests.Info
{
    [TestClass]
    public sealed class DatabentoCacheInfoTests
    {
        private const string Call = "SPXW  261016C06600000";

        private const string Put = "SPXW  261016P06600000";

        private static readonly DateTime Day = new(2026, 10, 16);

        private CacheFixture cache;

        [TestInitialize]
        public void Initialize()
        {
            this.cache = new CacheFixture();
        }

        [TestCleanup]
        public void Cleanup()
        {
            this.cache.Dispose();
        }

        [TestMethod]
        public async Task ReadAsync_DayFilesAndArchive_CountsEachSymbolDayOnce()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5);
            this.cache.SaveCbbo(Call, Day.AddDays(2), 6600.5);
            this.cache.WriteCbboFile(
                ArchiveTestRecords.BuiltUtc,
                0,
                DatabentoCacheVerifierTests.CbboArchiveDay(Call, Day, 2),
                DatabentoCacheVerifierTests.CbboArchiveDay(Put, Day.AddDays(-1), 2));
            this.cache.WriteJsonDayFile(Put, Day);
            File.WriteAllBytes(Path.Combine(this.cache.CbboDirectory, "left.tmp"), new byte[] { 1 });

            CacheInfoReport report = await DatabentoCacheInfo.ReadAsync(this.cache.Root);

            Assert.IsTrue(report.HasMetadata);
            Assert.AreEqual(CacheMetadata.UtcCutoff, report.DayCutoff);
            CacheSchemaInfo schema = report.Schemas.Single();
            Assert.AreEqual(CacheFixture.Opra, schema.Dataset);
            Assert.AreEqual(CacheFixture.Cbbo, schema.Schema);
            Assert.AreEqual(2, schema.DayFileCount);
            Assert.AreEqual(1, schema.ArchiveFileCount);
            CollectionAssert.AreEqual(new[] { ArchiveFormat.Parquet }, schema.ArchiveFormats.ToArray());
            Assert.AreEqual(2, schema.SymbolCount);
            Assert.AreEqual(3, schema.SymbolDayCount, "the call's day in both a day file and the archive counts once");
            Assert.AreEqual(new DateOnly(2026, 10, 15), schema.FirstDay);
            Assert.AreEqual(new DateOnly(2026, 10, 18), schema.LastDay);
            Assert.AreEqual(1, schema.LegacyFileCount);
            Assert.AreEqual(1, schema.TemporaryFileCount);
            Assert.IsTrue(schema.DayFileBytes > 0 && schema.ArchiveFileBytes > 0);
            Assert.IsNull(report.Backups);
        }

        [TestMethod]
        public async Task ReadAsync_ArchiveFileWhoseIndexCannotBeRead_IsListed_AndItsDaysLeftOut()
        {
            string path = this.cache.WriteCbboFile(ArchiveTestRecords.BuiltUtc, 0, DatabentoCacheVerifierTests.CbboArchiveDay(Put, Day, 2));
            File.WriteAllBytes(path, new byte[] { 1, 2, 3 });

            CacheInfoReport report = await DatabentoCacheInfo.ReadAsync(this.cache.Root);

            CacheSchemaInfo schema = report.Schemas.Single();
            StringAssert.StartsWith(schema.UnreadableArchiveFiles.Single(), Path.GetRelativePath(this.cache.Root, path));
            Assert.AreEqual(0, schema.SymbolDayCount);
        }

        [TestMethod]
        public async Task ReadAsync_RestoreAndLocks_AreReported()
        {
            CacheRestoreMarker.Write(this.cache.Root, "20261101T000000", new DateTime(2026, 11, 2, 3, 4, 5, DateTimeKind.Utc));
            using(CacheRootLock.Take(this.cache.Root, "the test"))
            {
                CacheInfoReport report = await DatabentoCacheInfo.ReadAsync(this.cache.Root);

                StringAssert.Contains(report.RestoreMarkerText, "backup 20261101T000000");
                Assert.IsTrue(report.CacheLockFileExists);
                Assert.IsFalse(report.OwnerLockFileExists);
            }
        }

        [TestMethod]
        public async Task ReadAsync_NoMetadata_ListsNoSchemas()
        {
            string emptyRoot = Path.Combine(this.cache.Folder, "Empty");
            Directory.CreateDirectory(emptyRoot);

            CacheInfoReport report = await DatabentoCacheInfo.ReadAsync(emptyRoot);

            Assert.IsFalse(report.HasMetadata);
            Assert.IsNull(report.MetadataError);
            Assert.AreEqual(0, report.Schemas.Count);
        }

        [TestMethod]
        public async Task ReadAsync_MetadataOfANewerVersion_IsReportedNotThrown()
        {
            File.WriteAllText(Path.Combine(this.cache.Root, CacheMetadata.FileName), "{\"formatVersion\": 99, \"dayCutoff\": \"UTC\"}");

            CacheInfoReport report = await DatabentoCacheInfo.ReadAsync(this.cache.Root);

            Assert.IsFalse(report.HasMetadata);
            Assert.IsNotNull(report.MetadataError);
        }

        [TestMethod]
        public async Task ReadAsync_BackupStore_ListsEachBackupWithItsStartAndSize()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5);
            LocalDirectoryBackupStore store = new(Path.Combine(this.cache.Folder, "Backups"));
            CacheBackupReport backup = await new DatabentoCacheBackup(new CacheBackupOptions
            {
                CacheRoot = this.cache.Root,
                Store = store,
                StagingFolder = Path.Combine(this.cache.Folder, "Staging"),
            }).BackUpAsync();

            CacheInfoReport report = await DatabentoCacheInfo.ReadAsync(this.cache.Root, store);

            CacheBackupInfo listed = report.Backups.Single();
            Assert.AreEqual(backup.Name, listed.Name);
            Assert.AreEqual(DateTimeKind.Utc, listed.StartUtc.Value.Kind);
            Assert.AreEqual(backup.Name, listed.StartUtc.Value.ToString("yyyyMMdd'T'HHmmss", System.Globalization.CultureInfo.InvariantCulture));
            Assert.IsTrue(listed.TarBytes > 0);
        }

        [TestMethod]
        public async Task ReadAsync_MissingRoot_Throws()
        {
            await Assert.ThrowsExceptionAsync<DirectoryNotFoundException>(() => DatabentoCacheInfo.ReadAsync(Path.Combine(this.cache.Folder, "None")));
            await Assert.ThrowsExceptionAsync<ArgumentException>(() => DatabentoCacheInfo.ReadAsync(string.Empty));
        }
    }
}
