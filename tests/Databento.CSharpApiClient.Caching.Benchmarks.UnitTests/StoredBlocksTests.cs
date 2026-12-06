using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.Benchmarks.UnitTests
{
    [TestClass]
    public sealed class StoredBlocksTests
    {
        private const int CbboRecordSize = 80;

        private const string Call = "SPXW  250306C05000000";

        private static readonly DateTime Day = new(2025, 3, 3, 0, 0, 0, DateTimeKind.Utc);

        [TestMethod]
        public async Task AddStored_AnHourOfAWholeDayBlock_SendsTheDay_AndTheClientKeepsExactlyTheHour()
        {
            using TestCache source = new();
            source.WriteCbbo(Call, Day, records: 120);
            BenchmarkSettings settings = await CompactedAsync(source);
            SymbolDay symbolDay = new(TestCache.Opra, "cbbo-1m", Call, Day);
            TransportDay hour = await RecordSchema.Get("cbbo-1m").ReadTransportHourAsync(symbolDay, PathOf(settings, symbolDay), 7, CancellationToken.None);
            using StoredBlocks stored = await StoredBlocks.OpenAsync(settings.CacheRoot, TestCache.Opra, "cbbo-1m", CancellationToken.None);
            using TransportMeasurer measurer = new(new[] { 3 }, DbnPackArchive.GetWordTransforms("cbbo-1m"));

            StoredRead read = await stored.ReadAsync(hour, CancellationToken.None);
            measurer.Add(new[] { hour });
            measurer.AddStored(new[] { hour }, new[] { read }, 0);
            TransportEncodingResult result = measurer.Result(TestCache.Opra, "cbbo-1m", "hour").Encodings.Single(encoding => encoding.Encoding == TransportMeasurer.Stored);

            Assert.AreEqual(1, result.Blocks, "the day's one block");
            Assert.AreEqual((120L * CbboRecordSize) - hour.Records.Length, result.ExcessRecordBytes, "the rest of the day is decoded and dropped");
            Assert.AreEqual(hour.Records.Length, result.KeptRecordBytes, "the hour's records are kept");
            Assert.IsTrue(hour.Records.Length > 0 && hour.Records.Length < 120 * CbboRecordSize);
        }

        [TestMethod]
        public async Task ReadAsync_AnHourOfOneSecondData_ReadsOnlyItsSlices()
        {
            using TestCache source = new();
            source.WriteCbbo1Sec(Call, Day, records: 240, TimeSpan.FromMinutes(1));
            BenchmarkSettings settings = await CompactedAsync(source);
            SymbolDay symbolDay = new(TestCache.Opra, "cbbo-1s", Call, Day);
            TransportDay hour = await RecordSchema.Get("cbbo-1s").ReadTransportHourAsync(symbolDay, PathOf(settings, symbolDay), 11, CancellationToken.None);
            using StoredBlocks stored = await StoredBlocks.OpenAsync(settings.CacheRoot, TestCache.Opra, "cbbo-1s", CancellationToken.None);
            using TransportMeasurer measurer = new(new[] { 3 }, DbnPackArchive.GetWordTransforms("cbbo-1s"));

            StoredRead read = await stored.ReadAsync(hour, CancellationToken.None);
            measurer.Add(new[] { hour });
            measurer.AddStored(new[] { hour }, new[] { read }, 0);
            TransportEncodingResult result = measurer.Result(TestCache.Opra, "cbbo-1s", "hour").Encodings.Single(encoding => encoding.Encoding == TransportMeasurer.Stored);

            // four hours of a record a minute from 13:30: an hour's 15-minute slices hold only its own records
            Assert.IsTrue(read.SliceBlocks.Count is >= 2 and <= 4, Invariant($"{read.SliceBlocks.Count} blocks"));
            Assert.AreEqual(read.SliceBlocks.Count, result.Blocks);
            Assert.AreEqual(0, result.ExcessRecordBytes);
        }

        [TestMethod]
        public async Task ReadAsync_ASymbolDayNoFileHolds_GivesNull()
        {
            using TestCache source = new();
            source.WriteCbbo(Call, Day, records: 5);
            BenchmarkSettings settings = await CompactedAsync(source);
            SymbolDay symbolDay = new(TestCache.Opra, "cbbo-1m", Call, Day);
            TransportDay day = await RecordSchema.Get("cbbo-1m").ReadTransportDayAsync(symbolDay, PathOf(settings, symbolDay), CancellationToken.None);
            TransportDay otherDay = new(new byte[] { 0 }, 1, Array.Empty<int>(), symbolDay with { Day = Day.AddDays(1) });
            using StoredBlocks stored = await StoredBlocks.OpenAsync(settings.CacheRoot, TestCache.Opra, "cbbo-1m", CancellationToken.None);

            Assert.AreEqual(1, (await stored.ReadAsync(day, CancellationToken.None)).SliceBlocks.Count);
            Assert.IsNull(await stored.ReadAsync(otherDay, CancellationToken.None));
        }

        [TestMethod]
        public async Task AddStored_KeptRecordsNotTheDays_Throws()
        {
            using TestCache source = new();
            source.WriteCbbo(Call, Day, records: 5);
            BenchmarkSettings settings = await CompactedAsync(source);
            SymbolDay symbolDay = new(TestCache.Opra, "cbbo-1m", Call, Day);
            TransportDay day = await RecordSchema.Get("cbbo-1m").ReadTransportDayAsync(symbolDay, PathOf(settings, symbolDay), CancellationToken.None);
            using StoredBlocks stored = await StoredBlocks.OpenAsync(settings.CacheRoot, TestCache.Opra, "cbbo-1m", CancellationToken.None);
            StoredRead read = await stored.ReadAsync(day, CancellationToken.None);
            using TransportMeasurer measurer = new(new[] { 3 }, DbnPackArchive.GetWordTransforms("cbbo-1m"));
            byte[] changed = day.Records.ToArray();
            changed[^1] ^= 1;
            TransportDay other = new(changed, 0, day.SliceRecordCounts, symbolDay, day.DayFilterTicks.ToArray());

            Assert.ThrowsException<InvalidDataException>(() => measurer.AddStored(new[] { other }, new[] { read }, 0));
        }

        [TestMethod]
        public async Task AddStored_WarmUp_CountsNothing()
        {
            using TestCache source = new();
            source.WriteCbbo(Call, Day, records: 5);
            BenchmarkSettings settings = await CompactedAsync(source);
            SymbolDay symbolDay = new(TestCache.Opra, "cbbo-1m", Call, Day);
            TransportDay day = await RecordSchema.Get("cbbo-1m").ReadTransportDayAsync(symbolDay, PathOf(settings, symbolDay), CancellationToken.None);
            using StoredBlocks stored = await StoredBlocks.OpenAsync(settings.CacheRoot, TestCache.Opra, "cbbo-1m", CancellationToken.None);
            using TransportMeasurer measurer = new(new[] { 3 }, DbnPackArchive.GetWordTransforms("cbbo-1m"));

            measurer.AddStored(new[] { day }, new[] { await stored.ReadAsync(day, CancellationToken.None) }, 100, count: false);

            Assert.IsFalse(measurer.Result(TestCache.Opra, "cbbo-1m", "day").Encodings.Any(encoding => encoding.Encoding == TransportMeasurer.Stored), "no response was counted");
        }

        [TestMethod]
        public void Result_ResponsesSkipped_GivesTheStoredRowTheirCount()
        {
            using TransportMeasurer measurer = new(new[] { 3 }, DbnPackArchive.GetWordTransforms("cbbo-1m"));

            measurer.SkipStored();
            measurer.SkipStored();

            Assert.AreEqual(2, measurer.Result(TestCache.Opra, "cbbo-1m", "day").Encodings.Single(encoding => encoding.Encoding == TransportMeasurer.Stored).SkippedResponses);
        }

        [TestMethod]
        public async Task OpenAsync_NoDbnPackFile_IsEmpty()
        {
            using TestCache source = new();
            source.WriteCbbo(Call, Day, records: 5);

            using StoredBlocks stored = await StoredBlocks.OpenAsync(source.Root, TestCache.Opra, "cbbo-1m", CancellationToken.None);

            Assert.IsTrue(stored.IsEmpty);
        }

        /// <summary>
        /// Imports the test cache into a run's folder and compacts the run's cache to DbnPack, as the run does with <c>compact</c> before <c>transport</c>
        /// </summary>
        private static async Task<BenchmarkSettings> CompactedAsync(TestCache source)
        {
            BenchmarkSettings settings = TransportStepTests.Settings(source);
            settings.ArchiveFormat = ArchiveFormat.DbnPack;
            await ImportStep.RunAsync(settings, CancellationToken.None);
            await MaintenanceSteps.CompactAsync(settings, "compact", CompactionMode.Auto, CancellationToken.None);
            return settings;
        }

        private static string PathOf(BenchmarkSettings settings, SymbolDay symbolDay)
        {
            return RealCache.List(settings.ReferenceRoot).PathOf(symbolDay);
        }
    }
}
