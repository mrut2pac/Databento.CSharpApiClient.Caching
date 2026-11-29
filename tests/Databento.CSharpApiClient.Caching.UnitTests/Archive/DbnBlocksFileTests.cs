// Ignore Spelling: Cbbo

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive.DbnBlocks;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.DataModel.Dbn;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZstdSharp;

namespace Databento.CSharpApiClient.Caching.UnitTests.Archive
{
    /// <summary>
    /// A DbnBlocks file holds each symbol-day as a block, found through its index: a read returns the exact DBN of the day file the block was
    /// made from, and the index keeps the writer's metadata and block order.
    /// </summary>
    [TestClass]
    public sealed class DbnBlocksFileTests
    {
        private const string Call = "SPXW  261016C06600000";

        private const string Put = "SPXW  261016P06600000";

        private string folder;

        [TestInitialize]
        public void Initialize()
        {
            this.folder = Path.Combine(Path.GetTempPath(), "dbnblocks-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(this.folder);
        }

        [TestCleanup]
        public void Cleanup()
        {
            Directory.Delete(this.folder, recursive: true);
        }

        [TestMethod]
        [DataRow((byte)DbnBlocksOrder.ByDayThenSymbol)]
        [DataRow((byte)DbnBlocksOrder.BySymbolThenDay)]
        public async Task ReadDbnAsync_EveryDayWritten_ReturnsItsDayFilesDbn(byte orderValue)
        {
            DbnBlocksOrder order = (DbnBlocksOrder)orderValue;
            Dictionary<(string Symbol, int Day), byte[]> days = new()
            {
                [(Put, 16)] = await this.WriteDayFileAsync(Put, 16, CacheFixture.CreateCbboRecords(4)),
                [(Call, 16)] = await this.WriteDayFileAsync(Call, 16, CacheFixture.CreateCbboRecords(5)),
                [(Call, 15)] = await this.WriteDayFileAsync(Call, 15, CacheFixture.CreateCbboRecords(2)),
                [(Call, 19)] = await this.WriteDayFileAsync(Call, 19, Array.Empty<CbboRecordDbn>()),
            };
            string path = await this.WriteFileAsync(days, order, "{\"what\": \"a test file\"}");

            using(DbnBlocksReader reader = await DbnBlocksReader.OpenAsync(path, CancellationToken.None))
            {
                Assert.AreEqual(4, reader.Index.Count);
                Assert.AreEqual("{\"what\": \"a test file\"}", reader.Index.Metadata);
                Assert.AreEqual(order, reader.Index.Order);
                foreach(KeyValuePair<(string Symbol, int Day), byte[]> day in days)
                {
                    CollectionAssert.AreEqual(Decompress(day.Value), await reader.ReadDbnAsync(day.Key.Symbol, day.Key.Day, CancellationToken.None), Invariant($"{day.Key.Symbol} {day.Key.Day}"));
                }

                Assert.IsNull(await reader.ReadDbnAsync(Put, 15, CancellationToken.None));
                Assert.IsNull(await reader.ReadDbnAsync("SPXW  261016C06700000", 16, CancellationToken.None));
            }
        }

        [TestMethod]
        public async Task ListByOffset_FileOfBothOrders_ListsTheBlocksAsWritten()
        {
            Dictionary<(string Symbol, int Day), byte[]> days = new()
            {
                [(Put, 15)] = await this.WriteDayFileAsync(Put, 15, CacheFixture.CreateCbboRecords(1)),
                [(Call, 16)] = await this.WriteDayFileAsync(Call, 16, CacheFixture.CreateCbboRecords(1)),
                [(Call, 15)] = await this.WriteDayFileAsync(Call, 15, CacheFixture.CreateCbboRecords(1)),
            };

            using(DbnBlocksReader byDay = await DbnBlocksReader.OpenAsync(await this.WriteFileAsync(days, DbnBlocksOrder.ByDayThenSymbol), CancellationToken.None))
            {
                CollectionAssert.AreEqual(new[] { (Call, 15), (Put, 15), (Call, 16) }, byDay.Index.ListByOffset().Select(entry => (entry.Symbol, (int)entry.Entry.Day)).ToArray());
            }

            using(DbnBlocksReader bySymbol = await DbnBlocksReader.OpenAsync(await this.WriteFileAsync(days, DbnBlocksOrder.BySymbolThenDay), CancellationToken.None))
            {
                CollectionAssert.AreEqual(new[] { (Call, 15), (Call, 16), (Put, 15) }, bySymbol.Index.ListByOffset().Select(entry => (entry.Symbol, (int)entry.Entry.Day)).ToArray());
            }
        }

        [TestMethod]
        public async Task ReadDbnAsync_ConcurrentReads_EachReturnsItsDay()
        {
            Dictionary<(string Symbol, int Day), byte[]> days = new();
            for(int day = 1; day <= 20; ++day)
            {
                days[(Call, day)] = await this.WriteDayFileAsync(Call, day, CacheFixture.CreateCbboRecords(day));
            }

            string path = await this.WriteFileAsync(days);

            using(DbnBlocksReader reader = await DbnBlocksReader.OpenAsync(path, CancellationToken.None))
            {
                byte[][] read = await Task.WhenAll(Enumerable.Range(0, 200).Select(i => Task.Run(() => reader.ReadDbnAsync(Call, (i % 20) + 1, CancellationToken.None))));
                for(int i = 0; i < read.Length; ++i)
                {
                    CollectionAssert.AreEqual(Decompress(days[(Call, (i % 20) + 1)]), read[i]);
                }
            }
        }

        [TestMethod]
        public async Task ReadDbnAsync_ReaderDisposed_Throws()
        {
            string path = await this.WriteFileAsync(new Dictionary<(string, int), byte[]> { [(Call, 16)] = await this.WriteDayFileAsync(Call, 16, CacheFixture.CreateCbboRecords(1)) });
            DbnBlocksReader reader = await DbnBlocksReader.OpenAsync(path, CancellationToken.None);
            reader.Dispose();

            await Assert.ThrowsExceptionAsync<ObjectDisposedException>(() => reader.ReadDbnAsync(Call, 16, CancellationToken.None));
        }

        [TestMethod]
        [DataRow((byte)DbnBlocksOrder.ByDayThenSymbol, Call, 16, Put, 15)]
        [DataRow((byte)DbnBlocksOrder.BySymbolThenDay, Put, 15, Call, 16)]
        [DataRow((byte)DbnBlocksOrder.BySymbolThenDay, Call, 16, Call, 16)]
        public async Task WriteAsync_BlocksOutOfOrderOrTwice_Throws(byte orderValue, string firstSymbol, int firstDay, string secondSymbol, int secondDay)
        {
            DbnBlocksOrder order = (DbnBlocksOrder)orderValue;
            byte[] block = DbnBlock.FromDbn(Decompress(await this.WriteDayFileAsync(Call, 16, CacheFixture.CreateCbboRecords(1))));
            DbnBlocksDay[] blocks = { new(firstSymbol, firstDay, 1, block), new(secondSymbol, secondDay, 1, block) };

            await using(MemoryStream stream = new())
            {
                await Assert.ThrowsExceptionAsync<ArgumentException>(() => DbnBlocksFile.WriteAsync(stream, "metadata", order, ToAsync(blocks), CancellationToken.None));
            }
        }

        [TestMethod]
        public async Task OpenAsync_TrailerCut_Throws()
        {
            string path = await this.WriteFileAsync(new Dictionary<(string, int), byte[]> { [(Call, 16)] = await this.WriteDayFileAsync(Call, 16, CacheFixture.CreateCbboRecords(3)) });
            byte[] bytes = File.ReadAllBytes(path);
            File.WriteAllBytes(path, bytes[..^1]);

            await Assert.ThrowsExceptionAsync<InvalidDataException>(() => DbnBlocksReader.OpenAsync(path, CancellationToken.None));
        }

        [TestMethod]
        [DataRow("leading magic", DisplayName = "a leading magic of no DbnBlocks file")]
        [DataRow("index cut", DisplayName = "an index cut short")]
        [DataRow("order", DisplayName = "an order of no build")]
        [DataRow("metadata length", DisplayName = "a metadata length past the index")]
        [DataRow("negative offset", DisplayName = "a block before the magic")]
        [DataRow("offset past blocks", DisplayName = "a block in the index")]
        [DataRow("negative length", DisplayName = "a negative block length")]
        [DataRow("duplicate", DisplayName = "a symbol-day listed twice")]
        public async Task OpenAsync_IndexOrMagicCorrupt_ThrowsInvalidData(string corruption)
        {
            string path = await this.WriteFileAsync(new Dictionary<(string, int), byte[]>
            {
                [(Call, 15)] = await this.WriteDayFileAsync(Call, 15, CacheFixture.CreateCbboRecords(2)),
                [(Call, 16)] = await this.WriteDayFileAsync(Call, 16, CacheFixture.CreateCbboRecords(3)),
            }, metadata: "m");
            byte[] bytes = File.ReadAllBytes(path);
            long indexOffset = BitConverter.ToInt64(bytes, bytes.Length - DbnBlocksFile.TrailerLength);
            int indexLength = BitConverter.ToInt32(bytes, bytes.Length - DbnBlocksFile.TrailerLength + sizeof(long));

            // the index: metadata length (4), "m", order (1), symbol count (4), symbol length (2) and symbol, day count (4), then the days
            int order = (int)indexOffset + 4 + 1;
            int firstDay = order + 1 + 4 + 2 + Call.Length + 4;
            switch(corruption)
            {
                case "leading magic":
                    bytes[0] ^= 0xFF;
                    break;
                case "index cut":
                    // the trailer moved up over the index's last bytes, which then end inside a day
                    byte[] trailer = bytes[^DbnBlocksFile.TrailerLength..];
                    BitConverter.GetBytes(indexLength - 5).CopyTo(trailer, sizeof(long));
                    bytes = bytes[..^(DbnBlocksFile.TrailerLength + 5)].Concat(trailer).ToArray();
                    break;
                case "order":
                    bytes[order] = 9;
                    break;
                case "metadata length":
                    BitConverter.GetBytes(int.MaxValue).CopyTo(bytes, (int)indexOffset);
                    break;
                case "negative offset":
                    BitConverter.GetBytes(-1L).CopyTo(bytes, firstDay + 1);
                    break;
                case "offset past blocks":
                    BitConverter.GetBytes(indexOffset).CopyTo(bytes, firstDay + 1);
                    break;
                case "negative length":
                    BitConverter.GetBytes(-1).CopyTo(bytes, firstDay + 1 + 8);
                    break;
                default:
                    // the second day made the first's
                    bytes[firstDay + 17] = bytes[firstDay];
                    break;
            }

            File.WriteAllBytes(path, bytes);

            await Assert.ThrowsExceptionAsync<InvalidDataException>(() => DbnBlocksReader.OpenAsync(path, CancellationToken.None));
        }

        [TestMethod]
        public async Task WriteAsync_SymbolTooLongForTheIndex_Throws()
        {
            string symbol = new('X', ushort.MaxValue + 1);
            DbnBlocksDay[] blocks = { new(symbol, 16, 0, DbnBlock.FromDbn(Decompress(await this.WriteDayFileAsync(Call, 16, Array.Empty<CbboRecordDbn>())))) };

            await using(MemoryStream stream = new())
            {
                await Assert.ThrowsExceptionAsync<ArgumentException>(() => DbnBlocksFile.WriteAsync(stream, "metadata", DbnBlocksOrder.BySymbolThenDay, ToAsync(blocks), CancellationToken.None));
            }
        }

        private static byte[] Decompress(byte[] dayFile)
        {
            using MemoryStream source = new(dayFile, writable: false);
            using DecompressionStream zstd = new(source);
            using MemoryStream target = new();
            zstd.CopyTo(target);
            return target.ToArray();
        }

        private static async IAsyncEnumerable<DbnBlocksDay> ToAsync(IEnumerable<DbnBlocksDay> blocks)
        {
            foreach(DbnBlocksDay block in blocks)
            {
                await Task.Yield();
                yield return block;
            }
        }

        /// <summary>
        /// Writes the day files as blocks of a file, in the order's order
        /// </summary>
        private async Task<string> WriteFileAsync(Dictionary<(string Symbol, int Day), byte[]> dayFiles, DbnBlocksOrder order = DbnBlocksOrder.ByDayThenSymbol, string metadata = "metadata")
        {
            IEnumerable<KeyValuePair<(string Symbol, int Day), byte[]>> sorted = dayFiles.Order(Comparer<KeyValuePair<(string Symbol, int Day), byte[]>>.Create((a, b) => DbnBlocksOrders.Compare(order, a.Key.Symbol, a.Key.Day, b.Key.Symbol, b.Key.Day)));
            List<DbnBlocksDay> blocks = sorted.Select(day => new DbnBlocksDay(day.Key.Symbol, day.Key.Day, 1, DbnBlock.FromDbn(Decompress(day.Value)))).ToList();
            string path = Path.Combine(this.folder, Guid.NewGuid().ToString("N") + DbnBlocksFile.Extension);
            await using(FileStream stream = File.Create(path))
            {
                await DbnBlocksFile.WriteAsync(stream, metadata, order, ToAsync(blocks), CancellationToken.None);
            }

            return path;
        }

        /// <summary>
        /// Writes a day file as the cache does
        /// </summary>
        /// <returns>The day file's bytes</returns>
        private async Task<byte[]> WriteDayFileAsync(string symbol, int day, CbboRecordDbn[] records)
        {
            string path = Path.Combine(this.folder, Invariant($"{symbol.Replace(' ', '_')}-{day}.dbn.zst"));
            await DayFile.WriteAsync(path, DayFileFormats.Cbbo1Min, CacheFixture.Opra, symbol, new DateTime(2026, 10, day, 0, 0, 0, DateTimeKind.Utc), records, overwrite: true, CancellationToken.None);
            return File.ReadAllBytes(path);
        }
    }
}
