using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.Benchmarks.UnitTests
{
    [TestClass]
    public sealed class TransportMeasurerTests
    {
        private const int CbboRecordSize = 80;

        private static readonly DateTime Day = new(2025, 3, 3, 0, 0, 0, DateTimeKind.Utc);

        [TestMethod]
        public async Task ReadAsync_OneMinuteDay_IsItsRecordsInOneSlice()
        {
            using TestCache cache = new();
            string path = cache.WriteCbbo("SPXW  250306C05000000", Day, records: 5);

            TransportDay day = await ReadAsync("cbbo-1m", "SPXW  250306C05000000", path);

            Assert.AreEqual(5 * CbboRecordSize, day.Records.Length);
            Assert.AreEqual(CbboRecordSize, day.RecordSize);
            CollectionAssert.AreEqual(new[] { 5 }, day.SliceRecordCounts.ToArray());
        }

        [TestMethod]
        public async Task ReadAsync_OneSecondDay_IsCutIntoFifteenMinuteSlices_AsCompactionCutsIt()
        {
            using TestCache cache = new();

            // 13:30, 13:37:30, 13:45 and 13:52:30: two in the slice from 13:30, two in the one from 13:45
            string path = cache.WriteCbbo1Sec("SPXW  250306C05000000", Day, records: 4, TimeSpan.FromMinutes(7.5));

            TransportDay day = await ReadAsync("cbbo-1s", "SPXW  250306C05000000", path);

            CollectionAssert.AreEqual(new[] { 2, 2 }, day.SliceRecordCounts.ToArray());
        }

        [TestMethod]
        public async Task ReadHourAsync_OneSecondDay_IsTheRecordsOfOneWholeUtcHour_CutIntoItsSlices()
        {
            using TestCache cache = new();

            // 16 records from 13:30 every 7.5 minutes, the last at 15:22:30: 4 in hour 13, 8 in hour 14 and 4 in hour 15, two in each 15 minutes
            string path = cache.WriteCbbo1Sec("SPXW  250306C05000000", Day, records: 16, TimeSpan.FromMinutes(7.5));
            SymbolDay symbolDay = new(TestCache.Opra, "cbbo-1s", "SPXW  250306C05000000", Day);

            for(int seed = 0; seed < 10; ++seed)
            {
                TransportDay hour = await RecordSchema.Get("cbbo-1s").ReadTransportHourAsync(symbolDay, path, seed, CancellationToken.None);
                TransportDay again = await RecordSchema.Get("cbbo-1s").ReadTransportHourAsync(symbolDay, path, seed, CancellationToken.None);

                ulong[] times = Enumerable.Range(0, hour.Records.Length / CbboRecordSize)
                    .Select(index => BinaryPrimitives.ReadUInt64LittleEndian(hour.Records.Span.Slice((index * CbboRecordSize) + 8)))
                    .ToArray();
                Assert.AreEqual(1, times.Select(time => time / 3_600_000_000_000UL).Distinct().Count(), "one UTC hour");
                CollectionAssert.Contains(new[] { 4, 8 }, times.Length);
                Assert.IsTrue(hour.SliceRecordCounts.All(count => count == 2));
                Assert.AreEqual(times.Length, hour.RecordCount);
                CollectionAssert.AreEqual(hour.Records.ToArray(), again.Records.ToArray(), "the same seed, the same hour");
            }
        }

        [TestMethod]
        public async Task ReadHourAsync_OneMinuteDay_IsOneBlockOfTheHour()
        {
            using TestCache cache = new();
            string path = cache.WriteCbbo("SPXW  250306C05000000", Day, records: 90);
            SymbolDay symbolDay = new(TestCache.Opra, "cbbo-1m", "SPXW  250306C05000000", Day);

            TransportDay hour = await RecordSchema.Get("cbbo-1m").ReadTransportHourAsync(symbolDay, path, 1, CancellationToken.None);

            // 13:30 to 14:59: 30 records in hour 13, 60 in hour 14
            CollectionAssert.Contains(new[] { 30, 60 }, hour.RecordCount);
            CollectionAssert.AreEqual(new[] { hour.RecordCount }, hour.SliceRecordCounts.ToArray());
        }

        [TestMethod]
        public async Task MergeByTime_TwoContractsOfADay_InterleavesThemByTime_EachInItsOwnOrder()
        {
            using TestCache cache = new();
            TransportDay call = await ReadAsync("cbbo-1m", "SPXW  250306C05000000", cache.WriteCbbo("SPXW  250306C05000000", Day, records: 3));
            TransportDay put = await ReadAsync("cbbo-1m", "SPXW  250306P05000000", cache.WriteCbbo("SPXW  250306P05000000", Day, records: 3));

            byte[] merged = TransportMeasurer.MergeByTime(new[] { call, put });

            // the two quote the same minutes, so a tie goes to the day listed first
            byte[] expected = Enumerable.Range(0, 3)
                .SelectMany(index => Record(call, index).Concat(Record(put, index)))
                .ToArray();
            CollectionAssert.AreEqual(expected, merged);
        }

        [TestMethod]
        public async Task MergeByTime_OneSymbolsDays_KeepsThemInDayOrder()
        {
            using TestCache cache = new();
            TransportDay first = await ReadAsync("cbbo-1m", "SPXW  250306C05000000", cache.WriteCbbo("SPXW  250306C05000000", Day, records: 2));
            TransportDay second = await ReadAsync("cbbo-1m", "SPXW  250306C05000000", cache.WriteCbbo("SPXW  250306C05000000", Day.AddDays(1), records: 2), Day.AddDays(1));

            byte[] merged = TransportMeasurer.MergeByTime(new[] { first, second });

            CollectionAssert.AreEqual(first.Records.ToArray().Concat(second.Records.ToArray()).ToArray(), merged);
        }

        [TestMethod]
        public async Task Add_ThenResult_CountsTheResponseAndGivesEachLevelAndTheBlocksTheirBytes()
        {
            using TestCache cache = new();
            TransportDay call = await ReadAsync("cbbo-1m", "SPXW  250306C05000000", cache.WriteCbbo("SPXW  250306C05000000", Day, records: 30));
            TransportDay put = await ReadAsync("cbbo-1m", "SPXW  250306P05000000", cache.WriteCbbo("SPXW  250306P05000000", Day, records: 20));
            using TransportMeasurer measurer = new(new[] { 3, 9 }, DbnPackArchive.GetWordTransforms("cbbo-1m"));

            measurer.Add(new[] { call });
            measurer.Add(new[] { call, put });
            TransportResult result = measurer.Result(TestCache.Opra, "cbbo-1m", "chain");

            Assert.AreEqual(2, result.Responses);
            Assert.AreEqual(80, result.Records);
            Assert.AreEqual(80L * CbboRecordSize, result.RecordBytes);
            CollectionAssert.AreEqual(
                new[] { "zstd 3", "zstd 9", "DbnBlock WordTransformShuffleZstd", "DbnBlock Smallest", "DbnBlock ZstdOnly" },
                result.Encodings.Select(encoding => encoding.Encoding).ToArray());
            Assert.IsTrue(result.Encodings.All(encoding => encoding.Bytes > 0 && encoding.Bytes < result.RecordBytes));
        }

        [TestMethod]
        public async Task Add_ADayOfTwoSlices_SendsABlockForEach_AndCountsAllItsRecords()
        {
            using TestCache cache = new();
            TransportDay day = await ReadAsync("cbbo-1s", "SPXW  250306C05000000", cache.WriteCbbo1Sec("SPXW  250306C05000000", Day, records: 40, TimeSpan.FromMinutes(0.5)));
            using TransportMeasurer measurer = new(new[] { 3 }, DbnPackArchive.GetWordTransforms("cbbo-1s"));

            measurer.Add(new[] { day });
            TransportResult result = measurer.Result(TestCache.Opra, "cbbo-1s", "day");

            Assert.AreEqual(2, day.SliceRecordCounts.Count);
            Assert.AreEqual(40, result.Records);
            Assert.AreEqual(40L * CbboRecordSize, result.RecordBytes);
            Assert.IsTrue(result.Encodings.Where(encoding => encoding.Encoding.StartsWith("DbnBlock", StringComparison.Ordinal)).All(encoding => encoding.Bytes > 0 && encoding.Blocks == 2));
        }

        [TestMethod]
        public async Task Add_ADayOfNoRecords_SendsNothing()
        {
            using TestCache cache = new();
            TransportDay day = await ReadAsync("cbbo-1m", "SPXW  250306C05000000", cache.WriteCbbo("SPXW  250306C05000000", Day, records: 0));
            using TransportMeasurer measurer = new(new[] { 3 }, DbnPackArchive.GetWordTransforms("cbbo-1m"));

            measurer.Add(new[] { day });
            TransportResult result = measurer.Result(TestCache.Opra, "cbbo-1m", "day");

            Assert.AreEqual(0, day.SliceRecordCounts.Count);
            Assert.AreEqual(1, result.Responses);
            Assert.AreEqual(0, result.RecordBytes);
            Assert.IsTrue(result.Encodings.Where(encoding => encoding.Encoding.StartsWith("DbnBlock", StringComparison.Ordinal)).All(encoding => encoding.Bytes == 0 && encoding.Blocks == 0));
        }

        [TestMethod]
        public async Task Add_EachEncodingChoice_WritesItsBlocksInTheEncodingItNames_AndSmallestNoLarger()
        {
            using TestCache cache = new();
            TransportDay day = await ReadAsync("cbbo-1m", "SPXW  250306C05000000", cache.WriteCbbo("SPXW  250306C05000000", Day, records: 300));
            TransportDay lone = await ReadAsync("cbbo-1m", "SPXW  250306P05000000", cache.WriteCbbo("SPXW  250306P05000000", Day, records: 1));
            using TransportMeasurer measurer = new(new[] { 3 }, DbnPackArchive.GetWordTransforms("cbbo-1m"));

            measurer.Add(new[] { day, lone });
            TransportResult result = measurer.Result(TestCache.Opra, "cbbo-1m", "chain");

            TransportEncodingResult smallest = result.Encodings.Single(encoding => encoding.Encoding == "DbnBlock Smallest");
            TransportEncodingResult zstdOnly = result.Encodings.Single(encoding => encoding.Encoding == "DbnBlock ZstdOnly");
            TransportEncodingResult transformed = result.Encodings.Single(encoding => encoding.Encoding == "DbnBlock WordTransformShuffleZstd");
            Assert.AreEqual((2, 2), (zstdOnly.Blocks, zstdOnly.ZstdBlocks), "every block in plain zstd");
            Assert.AreEqual((2, 0), (transformed.Blocks, transformed.ZstdBlocks), "every block in encoding 2");
            Assert.AreEqual(2, smallest.Blocks);
            Assert.IsTrue(smallest.Bytes <= zstdOnly.Bytes && smallest.Bytes <= transformed.Bytes, Invariant($"{smallest.Bytes} against {zstdOnly.Bytes} and {transformed.Bytes}"));
            Assert.IsTrue(result.Encodings.Where(encoding => encoding.Encoding.StartsWith("zstd", StringComparison.Ordinal)).All(encoding => encoding.Blocks == 0));
        }

        [TestMethod]
        public void Result_LevelsOutOfOrder_AreReportedInAscendingOrder()
        {
            using TransportMeasurer measurer = new(new[] { 19, 3, 9 }, DbnPackArchive.GetWordTransforms("cbbo-1m"));

            TransportResult result = measurer.Result(TestCache.Opra, "cbbo-1m", "day");

            CollectionAssert.AreEqual(
                new[] { "zstd 3", "zstd 9", "zstd 19", "DbnBlock WordTransformShuffleZstd", "DbnBlock Smallest", "DbnBlock ZstdOnly" },
                result.Encodings.Select(encoding => encoding.Encoding).ToArray());
        }

        [TestMethod]
        public async Task WarmUp_CountsNothing()
        {
            using TestCache cache = new();
            TransportDay day = await ReadAsync("cbbo-1m", "SPXW  250306C05000000", cache.WriteCbbo("SPXW  250306C05000000", Day, records: 5));
            using TransportMeasurer measurer = new(new[] { 3 }, DbnPackArchive.GetWordTransforms("cbbo-1m"));

            measurer.WarmUp(new[] { day });
            TransportResult result = measurer.Result(TestCache.Opra, "cbbo-1m", "day");

            Assert.AreEqual(0, result.Responses);
            Assert.IsTrue(result.Encodings.All(encoding => encoding.Bytes == 0 && encoding.EncodeMs == 0));
        }

        [TestMethod]
        public void Result_OfNoResponse_IsZeroes()
        {
            using TransportMeasurer measurer = new(new[] { 3 }, DbnPackArchive.GetWordTransforms("cbbo-1m"));

            TransportResult result = measurer.Result(TestCache.Opra, "cbbo-1m", "day");

            Assert.AreEqual(0, result.Responses);
            Assert.IsTrue(result.Encodings.All(encoding => encoding.Bytes == 0));
        }

        [TestMethod]
        public async Task MergeByTime_IsOrderedByEventTime()
        {
            using TestCache cache = new();
            TransportDay call = await ReadAsync("cbbo-1m", "SPXW  250306C05000000", cache.WriteCbbo("SPXW  250306C05000000", Day, records: 4));
            TransportDay put = await ReadAsync("cbbo-1m", "SPY   250306P00500000", cache.WriteCbbo("SPY   250306P00500000", Day, records: 6));

            byte[] merged = TransportMeasurer.MergeByTime(new[] { put, call });

            ulong[] times = Enumerable.Range(0, merged.Length / CbboRecordSize).Select(index => BinaryPrimitives.ReadUInt64LittleEndian(merged.AsSpan((index * CbboRecordSize) + 8))).ToArray();
            CollectionAssert.AreEqual(times.Order().ToArray(), times);
            Assert.AreEqual(10 * CbboRecordSize, merged.Length);
        }

        private static byte[] Record(TransportDay day, int index)
        {
            return day.Records.Slice(index * day.RecordSize, day.RecordSize).ToArray();
        }

        private static Task<TransportDay> ReadAsync(string schema, string symbol, string path, DateTime? day = null)
        {
            SymbolDay symbolDay = new(TestCache.Opra, schema, symbol, day ?? Day);
            return RecordSchema.Get(schema).ReadTransportDayAsync(symbolDay, path, CancellationToken.None);
        }
    }
}
