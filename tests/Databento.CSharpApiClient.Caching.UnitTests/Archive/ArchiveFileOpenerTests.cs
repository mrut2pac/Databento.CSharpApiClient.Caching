using System;
using System.IO;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Archive.Schemas;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.DataModel;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests.Archive
{
    /// <summary>
    /// An archive file opens in the format its extension names.
    /// </summary>
    [TestClass]
    public sealed class ArchiveFileOpenerTests
    {
        private static readonly DateTime BuiltUtc = new(2026, 11, 18, 2, 15, 0, DateTimeKind.Utc);

        private string folder;

        [TestInitialize]
        public void Initialize()
        {
            this.folder = Path.Combine(Path.GetTempPath(), "ArchiveFileOpenerTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(this.folder);
        }

        [TestCleanup]
        public void Cleanup()
        {
            Directory.Delete(this.folder, recursive: true);
        }

        [TestMethod]
        public async Task OpenAsync_ParquetFile_ReadsItsDays()
        {
            ArchiveFileIdentity identity = new(CacheFixture.Opra, CacheFixture.Cbbo, "SPXW.OPT", 2026, 10, "UTC", BuiltUtc);
            string path = ArchiveTestRecords.WriteFile(new CbboArchiveSchema(RType.Cbbo1M), this.folder, identity, CacheFixture.CbboDay("SPXW  261016C06600000", 3));

            IArchiveFileReader<DataModel.Dbn.CbboRecordDbn> reader = await ArchiveFileOpener.OpenAsync(path, DayFileFormats.Cbbo1Min);
            await using(reader)
            {
                Assert.AreEqual(1, reader.Index.Entries.Count);
                Assert.AreEqual(3, (await reader.ReadSymbolDayAsync("SPXW  261016C06600000", new DateTime(2026, 10, 16, 0, 0, 0, DateTimeKind.Utc))).Length);
            }
        }

        [TestMethod]
        [DataRow("archive.dbn.zst")]
        [DataRow("archive.parquet.tmp")]
        public async Task OpenAsync_NoArchiveExtension_Throws(string fileName)
        {
            string path = Path.Combine(this.folder, fileName);
            File.WriteAllBytes(path, new byte[] { 1, 2, 3 });

            await Assert.ThrowsExceptionAsync<InvalidDataException>(() => ArchiveFileOpener.OpenAsync(path, DayFileFormats.Cbbo1Min));
        }
    }
}
