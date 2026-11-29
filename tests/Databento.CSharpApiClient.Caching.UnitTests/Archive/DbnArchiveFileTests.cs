// Ignore Spelling: Cbbo

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive.Dbn;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.DataModel.Dbn;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests.Archive
{
    /// <summary>
    /// A DBN archive file holds each symbol-day's day file as written, found through its index: a read returns the day file's records.
    /// </summary>
    [TestClass]
    public sealed class DbnArchiveFileTests
    {
        private const string Call = "SPXW  261016C06600000";

        private const string Put = "SPXW  261016P06600000";

        private string folder;

        [TestInitialize]
        public void Initialize()
        {
            this.folder = Path.Combine(Path.GetTempPath(), "dbnarchive-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(this.folder);
        }

        [TestCleanup]
        public void Cleanup()
        {
            Directory.Delete(this.folder, recursive: true);
        }

        [TestMethod]
        [DataRow((byte)DbnArchiveOrder.ByDayThenSymbol)]
        [DataRow((byte)DbnArchiveOrder.BySymbolThenDay)]
        public async Task ReadSymbolDayAsync_EveryDayWritten_ReturnsItsDayFilesRecords(byte orderValue)
        {
            DbnArchiveOrder order = (DbnArchiveOrder)orderValue;
            Dictionary<(string Symbol, int Day), CbboRecordDbn[]> days = new()
            {
                [(Put, 16)] = CacheFixture.CreateCbboRecords(4),
                [(Call, 16)] = CacheFixture.CreateCbboRecords(5),
                [(Call, 15)] = CacheFixture.CreateCbboRecords(2),
                [(Call, 19)] = Array.Empty<CbboRecordDbn>(),
            };
            string path = await this.WriteArchiveAsync(days, order);

            using(DbnArchiveReader reader = await DbnArchiveReader.OpenAsync(path, CancellationToken.None))
            {
                Assert.AreEqual(4, reader.Index.Count);
                Assert.AreEqual("version", reader.Index.VersionName);
                Assert.AreEqual(order, reader.Index.Order);
                foreach(KeyValuePair<(string Symbol, int Day), CbboRecordDbn[]> day in days)
                {
                    CbboRecordDbn[] read = await reader.ReadSymbolDayAsync(DayFileFormats.Cbbo1Min, day.Key.Symbol, day.Key.Day, CancellationToken.None);
                    CollectionAssert.AreEqual(day.Value.Select(record => record.ToString()).ToArray(), read.Select(record => record.ToString()).ToArray(), Invariant($"{day.Key.Symbol} {day.Key.Day}"));
                }

                Assert.IsNull(await reader.ReadSymbolDayAsync(DayFileFormats.Cbbo1Min, Put, 15, CancellationToken.None));
                Assert.IsNull(await reader.ReadSymbolDayAsync(DayFileFormats.Cbbo1Min, "SPXW  261016C06700000", 16, CancellationToken.None));
            }
        }

        [TestMethod]
        public async Task ReadSymbolDayAsync_ConcurrentReads_EachReturnsItsDay()
        {
            Dictionary<(string Symbol, int Day), CbboRecordDbn[]> days = Enumerable.Range(1, 20).ToDictionary(day => (Call, day), day => CacheFixture.CreateCbboRecords(day));
            string path = await this.WriteArchiveAsync(days);

            using(DbnArchiveReader reader = await DbnArchiveReader.OpenAsync(path, CancellationToken.None))
            {
                int[] counts = await Task.WhenAll(Enumerable.Range(0, 200).Select(i => Task.Run(async () => (await reader.ReadSymbolDayAsync(DayFileFormats.Cbbo1Min, Call, (i % 20) + 1, CancellationToken.None)).Length)));
                CollectionAssert.AreEqual(Enumerable.Range(0, 200).Select(i => (i % 20) + 1).ToArray(), counts);
            }
        }

        [TestMethod]
        [DataRow((byte)DbnArchiveOrder.ByDayThenSymbol, Call, 16, Put, 15)]
        [DataRow((byte)DbnArchiveOrder.BySymbolThenDay, Put, 15, Call, 16)]
        [DataRow((byte)DbnArchiveOrder.BySymbolThenDay, Call, 16, Call, 16)]
        public async Task WriteAsync_BlocksOutOfOrderOrTwice_Throws(byte orderValue, string firstSymbol, int firstDay, string secondSymbol, int secondDay)
        {
            DbnArchiveOrder order = (DbnArchiveOrder)orderValue;
            byte[] dayFile = File.ReadAllBytes(await this.WriteDayFileAsync(Call, 16, CacheFixture.CreateCbboRecords(1)));
            DbnArchiveBlock[] blocks = { new(firstSymbol, firstDay, 1, dayFile), new(secondSymbol, secondDay, 1, dayFile) };

            await using(MemoryStream stream = new())
            {
                await Assert.ThrowsExceptionAsync<ArgumentException>(() => DbnArchiveFile.WriteAsync(stream, "version", order, ToAsync(blocks), CancellationToken.None));
            }
        }

        [TestMethod]
        public async Task OpenAsync_TrailerCut_Throws()
        {
            string path = await this.WriteArchiveAsync(new Dictionary<(string, int), CbboRecordDbn[]> { [(Call, 16)] = CacheFixture.CreateCbboRecords(3) });
            byte[] bytes = File.ReadAllBytes(path);
            File.WriteAllBytes(path, bytes[..^1]);

            await Assert.ThrowsExceptionAsync<InvalidDataException>(() => DbnArchiveReader.OpenAsync(path, CancellationToken.None));
        }

        [TestMethod]
        public async Task ReadSymbolDayAsync_IndexCountingOtherRecords_Throws()
        {
            string dayFile = await this.WriteDayFileAsync(Call, 16, CacheFixture.CreateCbboRecords(3));
            string path = Path.Combine(this.folder, "wrong" + DbnArchiveFile.Extension);
            await using(FileStream stream = File.Create(path))
            {
                await DbnArchiveFile.WriteAsync(stream, "version", DbnArchiveOrder.ByDayThenSymbol, ToAsync(new[] { new DbnArchiveBlock(Call, 16, 4, File.ReadAllBytes(dayFile)) }), CancellationToken.None);
            }

            using(DbnArchiveReader reader = await DbnArchiveReader.OpenAsync(path, CancellationToken.None))
            {
                await Assert.ThrowsExceptionAsync<InvalidDataException>(() => reader.ReadSymbolDayAsync(DayFileFormats.Cbbo1Min, Call, 16, CancellationToken.None));
            }
        }

        private static async IAsyncEnumerable<DbnArchiveBlock> ToAsync(IEnumerable<DbnArchiveBlock> blocks)
        {
            foreach(DbnArchiveBlock block in blocks)
            {
                await Task.Yield();
                yield return block;
            }
        }

        private async Task<string> WriteArchiveAsync(Dictionary<(string Symbol, int Day), CbboRecordDbn[]> days, DbnArchiveOrder order = DbnArchiveOrder.ByDayThenSymbol)
        {
            List<DbnArchiveBlock> blocks = new();
            IEnumerable<KeyValuePair<(string Symbol, int Day), CbboRecordDbn[]>> sorted = days.Order(Comparer<KeyValuePair<(string Symbol, int Day), CbboRecordDbn[]>>.Create((a, b) => DbnArchiveOrders.Compare(order, a.Key.Symbol, a.Key.Day, b.Key.Symbol, b.Key.Day)));
            foreach(KeyValuePair<(string Symbol, int Day), CbboRecordDbn[]> day in sorted)
            {
                string dayFile = await this.WriteDayFileAsync(day.Key.Symbol, day.Key.Day, day.Value);
                blocks.Add(new DbnArchiveBlock(day.Key.Symbol, day.Key.Day, day.Value.Length, File.ReadAllBytes(dayFile)));
            }

            string path = Path.Combine(this.folder, "archive" + DbnArchiveFile.Extension);
            await using(FileStream stream = File.Create(path))
            {
                await DbnArchiveFile.WriteAsync(stream, "version", order, ToAsync(blocks), CancellationToken.None);
            }

            return path;
        }

        private async Task<string> WriteDayFileAsync(string symbol, int day, CbboRecordDbn[] records)
        {
            string path = Path.Combine(this.folder, Invariant($"{symbol.Replace(' ', '_')}-{day}.dbn.zst"));
            await DayFile.WriteAsync(path, DayFileFormats.Cbbo1Min, CacheFixture.Opra, symbol, new DateTime(2026, 10, day, 0, 0, 0, DateTimeKind.Utc), records, overwrite: true, CancellationToken.None);
            return path;
        }
    }
}
