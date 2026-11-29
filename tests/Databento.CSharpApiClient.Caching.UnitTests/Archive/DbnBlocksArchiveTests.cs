// Ignore Spelling: Cbbo

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Archive.DbnBlocks;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests.Archive
{
    /// <summary>
    /// The cache's DbnBlocks files: written from symbol-days with the file's identity in their index, read back as the records written, and
    /// refused when they hold another schema or disagree with their index.
    /// </summary>
    [TestClass]
    public sealed class DbnBlocksArchiveTests
    {
        private const string Call = "SPXW  261016C06600000";

        private const string Put = "SPXW  261016P06600000";

        private static readonly DateTime BuiltUtc = new(2026, 11, 18, 2, 15, 0, DateTimeKind.Utc);

        private static readonly DateTime October16 = new(2026, 10, 16);

        private string folder;

        [TestInitialize]
        public void Initialize()
        {
            this.folder = Path.Combine(Path.GetTempPath(), "DbnBlocksArchiveTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(this.folder);
        }

        [TestCleanup]
        public void Cleanup()
        {
            Directory.Delete(this.folder, recursive: true);
        }

        [TestMethod]
        public async Task OpenAsync_FileWritten_ReadsItsIdentityAndEveryRecord()
        {
            CbboRecordDbn[] call = CacheFixture.CreateCbboRecords(5);
            ArchiveFileIdentity identity = Identity();
            (string path, ArchiveIndex written) = await this.WriteAsync(identity, new ArchiveSymbolDay<ICbboRecord>(Call, October16, call), new ArchiveSymbolDay<ICbboRecord>(Put, October16, Array.Empty<ICbboRecord>()));

            IArchiveFileReader<CbboRecordDbn> reader = await ArchiveFileOpener.OpenAsync(path, DayFileFormats.Cbbo1Min);
            await using(reader)
            {
                Assert.AreEqual(written.ToJson(), reader.Index.ToJson());
                Assert.AreEqual(ArchiveFormat.DbnBlocks, reader.Index.Identity.Format);
                Assert.AreEqual(5L, reader.Index.RowCount);
                CollectionAssert.AreEqual(call.Select(record => record.ToString()).ToArray(), (await reader.ReadSymbolDayAsync(Call, October16)).Select(record => record.ToString()).ToArray());
                Assert.IsTrue((await reader.ReadSymbolDayAsync(Call, October16)).All(record => record.Symbol == Call));
                Assert.AreEqual(0, (await reader.ReadSymbolDayAsync(Put, October16)).Length);
                Assert.IsNull(await reader.ReadSymbolDayAsync(Call, October16.AddDays(1)));
                Assert.IsTrue(reader.EstimatedMemory > 0);
            }
        }

        [TestMethod]
        public void ToJson_DbnBlocksIdentity_NamesItsFormatAndReadsBack()
        {
            ArchiveIndex index = new(Identity(), new[] { new ArchiveIndexEntry(Call, 16, 3) });

            string json = index.ToJson();
            ArchiveIndex copy = ArchiveIndex.FromJson(json);

            StringAssert.Contains(json, "\"format\":\"dbnblocks\"");
            Assert.AreEqual(ArchiveFormat.DbnBlocks, copy.Identity.Format);
            Assert.AreEqual(json, copy.ToJson());
            Assert.IsFalse(new ArchiveIndex(Identity(ArchiveFormat.Parquet), Array.Empty<ArchiveIndexEntry>()).ToJson().Contains("\"format\"", StringComparison.Ordinal), "a Parquet file's index is as before");
        }

        [TestMethod]
        public void FromJson_FormatOfNoBuild_Throws()
        {
            string json = new ArchiveIndex(Identity(), Array.Empty<ArchiveIndexEntry>()).ToJson().Replace("\"dbnblocks\"", "\"orc\"", StringComparison.Ordinal);

            Assert.ThrowsException<InvalidDataException>(() => ArchiveIndex.FromJson(json));
        }

        [TestMethod]
        public async Task WriteAsync_IdentityOfParquet_Throws()
        {
            await using(MemoryStream stream = new())
            {
                await Assert.ThrowsExceptionAsync<ArgumentException>(() => DbnBlocksArchive.WriteAsync(stream, DayFileFormats.Cbbo1Min, Identity(ArchiveFormat.Parquet), DbnBlockOrder.BySymbolThenDay, ToAsync(Array.Empty<ArchiveSymbolDay<ICbboRecord>>()), CancellationToken.None));
            }
        }

        [TestMethod]
        public async Task OpenAsync_FileOfAnotherSchema_Throws()
        {
            (string path, _) = await this.WriteAsync(Identity(), new ArchiveSymbolDay<ICbboRecord>(Call, October16, CacheFixture.CreateCbboRecords(1)));

            await Assert.ThrowsExceptionAsync<InvalidDataException>(() => ArchiveFileOpener.OpenAsync(path, DayFileFormats.Tcbbo));
        }

        [TestMethod]
        public async Task OpenAsync_MetadataOfNoIdentity_Throws()
        {
            string path = Path.Combine(this.folder, "no-identity" + DbnBlocksFile.Extension);
            await using(FileStream stream = File.Create(path))
            {
                await DbnBlocksFile.WriteAsync(stream, "not an identity", DbnBlocksOrder.BySymbolThenDay, ToAsync(Array.Empty<DbnBlocksDay>()), CancellationToken.None);
            }

            await Assert.ThrowsExceptionAsync<InvalidDataException>(() => ArchiveFileOpener.OpenAsync(path, DayFileFormats.Cbbo1Min));
        }

        [TestMethod]
        public async Task ReadSymbolDayAsync_IndexCountingOtherRecords_Throws()
        {
            byte[] dbn = await DayFile.EncodeDbnAsync(DayFileFormats.Cbbo1Min, CacheFixture.Opra, Call, October16, CacheFixture.CreateCbboRecords(3), CancellationToken.None);
            string path = Path.Combine(this.folder, "wrong" + DbnBlocksFile.Extension);
            await using(FileStream stream = File.Create(path))
            {
                DbnBlocksDay day = new(Call, 16, 4, DbnBlock.FromDbn(dbn));
                await DbnBlocksFile.WriteAsync(stream, DbnBlocksArchive.IdentityJson(Identity()), DbnBlocksOrder.BySymbolThenDay, ToAsync(new[] { day }), CancellationToken.None);
            }

            IArchiveFileReader<CbboRecordDbn> reader = await ArchiveFileOpener.OpenAsync(path, DayFileFormats.Cbbo1Min);
            await using(reader)
            {
                await Assert.ThrowsExceptionAsync<InvalidDataException>(() => reader.ReadSymbolDayAsync(Call, October16));
            }
        }

        [TestMethod]
        public async Task ReadSymbolDayAsync_ReaderDisposed_ThrowsObjectDisposed()
        {
            (string path, _) = await this.WriteAsync(Identity(), new ArchiveSymbolDay<ICbboRecord>(Call, October16, CacheFixture.CreateCbboRecords(1)));
            IArchiveFileReader<CbboRecordDbn> reader = await ArchiveFileOpener.OpenAsync(path, DayFileFormats.Cbbo1Min);
            await reader.DisposeAsync();

            await Assert.ThrowsExceptionAsync<ObjectDisposedException>(() => reader.ReadSymbolDayAsync(Call, October16), "the catalog opens a file again on this exception alone");
        }

        private static ArchiveFileIdentity Identity(ArchiveFormat format = ArchiveFormat.DbnBlocks)
        {
            return new ArchiveFileIdentity(CacheFixture.Opra, CacheFixture.Cbbo, "SPXW.OPT", 2026, 10, "UTC", BuiltUtc, 0, format);
        }

        private static async IAsyncEnumerable<T> ToAsync<T>(IEnumerable<T> items)
        {
            foreach(T item in items)
            {
                await Task.Yield();
                yield return item;
            }
        }

        private async Task<(string Path, ArchiveIndex Index)> WriteAsync(ArchiveFileIdentity identity, params ArchiveSymbolDay<ICbboRecord>[] symbolDays)
        {
            string path = Path.Combine(this.folder, identity.FileName);
            await using(FileStream stream = File.Create(path))
            {
                ArchiveIndex index = await DbnBlocksArchive.WriteAsync(stream, DayFileFormats.Cbbo1Min, identity, DbnBlockOrder.BySymbolThenDay, ToAsync(symbolDays), CancellationToken.None);
                return (path, index);
            }
        }
    }
}
