// Ignore Spelling: Mbo Mbp dbnday

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Archive.DbnPack;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.Caching.UnitTests.Archive;
using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests.Cache
{
    /// <summary>
    /// The order-book schemas' day files: a one-day DbnPack in 15-minute slices, written slice by slice from a stream of records, holding exactly the blocks compaction encodes for the day,
    /// and read whole, by range or a slice at a time
    /// </summary>
    [TestClass]
    public sealed class DbnDayFileTests
    {
        private const string Symbol = "ESZ6";

        private static readonly DateTime October16 = new(2026, 10, 16);

        private static readonly DateTime Midnight = DateTime.SpecifyKind(October16, DateTimeKind.Utc);

        private string directory;

        private string DayPath => Path.Combine(this.directory, "16", "ESZ6_2026-10-16.UTC" + DbnDayFile.Extension);

        [TestInitialize]
        public void TestInitialize()
        {
            this.directory = Path.Combine(Path.GetTempPath(), "DbnDayFileTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(this.directory);
        }

        [TestCleanup]
        public void TestCleanup()
        {
            if(Directory.Exists(this.directory))
            {
                Directory.Delete(this.directory, recursive: true);
            }
        }

        [TestMethod]
        [DataRow(Schema.Mbo, true)]
        [DataRow(Schema.Mbp1, true)]
        [DataRow(Schema.Mbp10, true)]
        [DataRow(Schema.Tbbo, false)]
        [DataRow(Schema.Trades, false)]
        [DataRow(Schema.ConsolidatedBBO1Sec, false)]
        public void IsUsedFor_Schema_IsTheOrderBookSchemasOnly(string schema, bool expected)
        {
            Assert.AreEqual(expected, DbnDayFile.IsUsedFor(schema));
        }

        [TestMethod]
        public async Task WriteThenRead_OrderBookSchemas_ReadEveryValueBack()
        {
            await this.AssertRoundTripsAsync(DayFileFormats.Mbo);
            await this.AssertRoundTripsAsync(DayFileFormats.Mbp1);
            await this.AssertRoundTripsAsync(DayFileFormats.Mbp10);
        }

        [TestMethod]
        public async Task WriteAsync_Day_HoldsExactlyTheBlocksCompactionEncodesForIt()
        {
            // two records in slice 0, 13:30 then 13:29 in slice 54, and the day's last second, of instrument ids of their own
            Mbp10RecordDbn[] records = Mbp10ReceivedAt(5, 14 * 60, (13 * 3600) + (30 * 60), (13 * 3600) + (29 * 60), (24 * 3600) - 1);

            Assert.IsTrue(await DbnDayFile.WriteAsync(this.DayPath, DayFileFormats.Mbp10, Datasets.GlbxMdp3, Symbol, October16, ToAsync(records), overwrite: false, CancellationToken.None));

            byte[] dbn = await DayFile.EncodeDbnAsync(DayFileFormats.Mbp10, Datasets.GlbxMdp3, Symbol, October16, records, CancellationToken.None);
            DbnPackDay expected = DbnPackArchive.SliceDay(DayFileFormats.Mbp10, Symbol, October16, records, dbn, DbnPackSliceLength.FifteenMinutes);
            using(DbnPackReader file = await DbnPackReader.OpenAsync(this.DayPath, CancellationToken.None))
            {
                Assert.AreEqual(2, file.Index.FormatVersion);
                Assert.AreEqual(DbnPackSliceLength.FifteenMinutes, file.Index.SliceLength);
                Assert.AreEqual(1, file.Index.SymbolDayCount);
                DbnPackDay actual = await file.ReadDayAsync(Symbol, 16, CancellationToken.None);
                CollectionAssert.AreEqual(expected.HeaderBlock.ToArray(), actual.HeaderBlock.ToArray(), "the header names every instrument id of the day");
                CollectionAssert.AreEqual(new[] { 0, 54, 95 }, actual.Slices.Select(slice => slice.SliceNumber).ToArray());
                CollectionAssert.AreEqual(new[] { false, true, false }, actual.Slices.Select(slice => slice.HoldsEarlierRecords).ToArray(), "13:29 kept after 13:30, in its slice");
                Assert.AreEqual(expected.Slices.Count, actual.Slices.Count);
                for(int i = 0; i < expected.Slices.Count; ++i)
                {
                    Assert.AreEqual(expected.Slices[i].RecordCount, actual.Slices[i].RecordCount, Invariant($"slice {i}"));
                    CollectionAssert.AreEqual(expected.Slices[i].Block.ToArray(), actual.Slices[i].Block.ToArray(), Invariant($"slice {i}"));
                }

                CollectionAssert.AreEqual(dbn, await file.ReadDbnAsync(Symbol, 16, CancellationToken.None), "the day's exact DBN");
            }
        }

        [TestMethod]
        public async Task WriteAsync_RecordsOutsideTheDay_GoToItsFirstSliceMarkedAndItsLastSlice()
        {
            Mbp10RecordDbn[] records = Mbp10ReceivedAt(-60, 10 * 60, (24 * 3600) + 60);

            await DbnDayFile.WriteAsync(this.DayPath, DayFileFormats.Mbp10, Datasets.GlbxMdp3, Symbol, October16, ToAsync(records), overwrite: false, CancellationToken.None);

            using(DbnPackReader file = await DbnPackReader.OpenAsync(this.DayPath, CancellationToken.None))
            {
                DbnPackDay day = await file.ReadDayAsync(Symbol, 16, CancellationToken.None);
                CollectionAssert.AreEqual(new[] { 0, 95 }, day.Slices.Select(slice => slice.SliceNumber).ToArray());
                CollectionAssert.AreEqual(new[] { 2, 1 }, day.Slices.Select(slice => slice.RecordCount).ToArray());
                CollectionAssert.AreEqual(new[] { true, false }, day.Slices.Select(slice => slice.HoldsEarlierRecords).ToArray());
            }
        }

        [TestMethod]
        [DataRow(15 * 60, 30 * 60, new[] { 2 }, DisplayName = "one slice: 00:15 to 00:30")]
        [DataRow(0, (15 * 60) + 1, new[] { 0, 1, 2 }, DisplayName = "across a slice edge")]
        [DataRow(13 * 3600, (13 * 3600) + (15 * 60), new int[0], DisplayName = "a slice of no records")]
        [DataRow((23 * 3600) + (45 * 60), 24 * 3600, new[] { 5 }, DisplayName = "the day's last slice")]
        public async Task ReadAsync_Range_ReadsOnlyTheSlicesItCovers(int startSecond, int endSecond, int[] expected)
        {
            Mbp10RecordDbn[] records = Mbp10ReceivedAt(5, (14 * 60) + 59, 15 * 60, (13 * 3600) + (30 * 60), (13 * 3600) + (44 * 60), (24 * 3600) - 1);
            await DbnDayFile.WriteAsync(this.DayPath, DayFileFormats.Mbp10, Datasets.GlbxMdp3, Symbol, October16, ToAsync(records), overwrite: false, CancellationToken.None);

            Mbp10RecordDbn[] read = await DbnDayFile.ReadAsync(
                this.DayPath,
                DayFileFormats.Mbp10,
                new ArchiveTimeRange(Midnight.AddSeconds(startSecond), Midnight.AddSeconds(endSecond)),
                CancellationToken.None);

            CollectionAssert.AreEqual(expected.Select(i => records[i].TsReceivedUtc).ToArray(), read.Select(record => record.TsReceivedUtc).ToArray());
        }

        [TestMethod]
        public async Task ReadAsync_RecordKeptBehindALaterOne_IsAmongTheRecordsOfARangeEndingBeforeItsSlice()
        {
            // 00:10 arrives after 00:20 and stays in its slice, 1: a range of slice 0 alone still finds it
            Mbp10RecordDbn[] records = Mbp10ReceivedAt(5 * 60, 20 * 60, 10 * 60);
            await DbnDayFile.WriteAsync(this.DayPath, DayFileFormats.Mbp10, Datasets.GlbxMdp3, Symbol, October16, ToAsync(records), overwrite: false, CancellationToken.None);

            Mbp10RecordDbn[] read = await DbnDayFile.ReadAsync(this.DayPath, DayFileFormats.Mbp10, new ArchiveTimeRange(Midnight, Midnight.AddMinutes(15)), CancellationToken.None);

            CollectionAssert.AreEqual(
                new DateTime?[] { Midnight.AddMinutes(5), Midnight.AddMinutes(20), Midnight.AddMinutes(10) },
                read.Select(record => record.TsReceivedUtc).ToArray());
        }

        [TestMethod]
        public async Task ReadSlicesAsync_WholeDay_HandsOutEachSlicesRecordsInOrder()
        {
            Mbp10RecordDbn[] records = Mbp10ReceivedAt(5, 10, 15 * 60, (13 * 3600) + (30 * 60), (13 * 3600) + (29 * 60), (24 * 3600) - 1);
            await DbnDayFile.WriteAsync(this.DayPath, DayFileFormats.Mbp10, Datasets.GlbxMdp3, Symbol, October16, ToAsync(records), overwrite: false, CancellationToken.None);

            List<int> sliceSizes = new();
            List<Mbp10RecordDbn> read = new();
            await foreach(Mbp10RecordDbn[] slice in DbnDayFile.ReadSlicesAsync(this.DayPath, DayFileFormats.Mbp10, null, CancellationToken.None))
            {
                sliceSizes.Add(slice.Length);
                read.AddRange(slice);
            }

            CollectionAssert.AreEqual(new[] { 2, 1, 2, 1 }, sliceSizes);
            ArchiveTestRecords.AssertSameValues<IMbp10Record>(records, read.ToArray(), Symbol);
        }

        [TestMethod]
        public async Task WriteAsync_DayOfNoRecords_ReadsAsEmptyWholeOrInPart()
        {
            Assert.IsTrue(await DbnDayFile.WriteAsync(
                this.DayPath,
                DayFileFormats.Mbo,
                Datasets.GlbxMdp3,
                Symbol,
                October16,
                ToAsync(Array.Empty<MboRecordDbn>()),
                overwrite: false,
                CancellationToken.None));

            Assert.AreEqual(0, (await DbnDayFile.ReadAsync(this.DayPath, DayFileFormats.Mbo, null, CancellationToken.None)).Length);
            Assert.AreEqual(0, (await DbnDayFile.ReadAsync(this.DayPath, DayFileFormats.Mbo, new ArchiveTimeRange(Midnight, Midnight.AddHours(1)), CancellationToken.None)).Length);
        }

        [TestMethod]
        public async Task WriteAsync_Done_LeavesTheDayFileAloneInItsFolder()
        {
            Mbp10RecordDbn[] records = Mbp10ReceivedAt(5, 3600, 7200);

            await DbnDayFile.WriteAsync(this.DayPath, DayFileFormats.Mbp10, Datasets.GlbxMdp3, Symbol, October16, ToAsync(records), overwrite: false, CancellationToken.None);

            CollectionAssert.AreEqual(new[] { this.DayPath }, Directory.GetFiles(Path.GetDirectoryName(this.DayPath)), "no temporary or scratch file left");
        }

        [TestMethod]
        public async Task WriteAsync_FileThereAndNoOverwrite_KeepsIt()
        {
            await DbnDayFile.WriteAsync(this.DayPath, DayFileFormats.Mbp10, Datasets.GlbxMdp3, Symbol, October16, ToAsync(Mbp10ReceivedAt(5)), overwrite: false, CancellationToken.None);

            bool written = await DbnDayFile.WriteAsync(
                this.DayPath,
                DayFileFormats.Mbp10,
                Datasets.GlbxMdp3,
                Symbol,
                October16,
                ToAsync(Mbp10ReceivedAt(5, 10)),
                overwrite: false,
                CancellationToken.None);

            Assert.IsFalse(written);
            Assert.AreEqual(1, (await DbnDayFile.ReadAsync(this.DayPath, DayFileFormats.Mbp10, null, CancellationToken.None)).Length);
            Assert.AreEqual(1, Directory.GetFiles(Path.GetDirectoryName(this.DayPath)).Length);
        }

        [TestMethod]
        public async Task WriteAsync_FileThereAndOverwrite_ReplacesIt()
        {
            await DbnDayFile.WriteAsync(this.DayPath, DayFileFormats.Mbp10, Datasets.GlbxMdp3, Symbol, October16, ToAsync(Mbp10ReceivedAt(5)), overwrite: false, CancellationToken.None);

            bool written = await DbnDayFile.WriteAsync(
                this.DayPath,
                DayFileFormats.Mbp10,
                Datasets.GlbxMdp3,
                Symbol,
                October16,
                ToAsync(Mbp10ReceivedAt(5, 10)),
                overwrite: true,
                CancellationToken.None);

            Assert.IsTrue(written);
            Assert.AreEqual(2, (await DbnDayFile.ReadAsync(this.DayPath, DayFileFormats.Mbp10, null, CancellationToken.None)).Length);
        }

        [TestMethod]
        public async Task WriteAsync_RecordDbnCannotHold_ThrowsAndLeavesNoFile()
        {
            Mbp10RecordDbn[] records = Mbp10ReceivedAt(5, 3600);
            records[1].Price = double.PositiveInfinity;

            await Assert.ThrowsExceptionAsync<InvalidDataException>(
                () => DbnDayFile.WriteAsync(this.DayPath, DayFileFormats.Mbp10, Datasets.GlbxMdp3, Symbol, October16, ToAsync(records), overwrite: false, CancellationToken.None));

            Assert.AreEqual(0, Directory.GetFiles(Path.GetDirectoryName(this.DayPath)).Length, "no day, temporary or scratch file left");
        }

        [TestMethod]
        public async Task WriteAsync_StreamThatFails_ThrowsItsErrorAndLeavesNoFile()
        {
            await Assert.ThrowsExceptionAsync<IOException>(
                () => DbnDayFile.WriteAsync(
                    this.DayPath,
                    DayFileFormats.Mbp10,
                    Datasets.GlbxMdp3,
                    Symbol,
                    October16,
                    FailingAfter(Mbp10ReceivedAt(5, 3600)),
                    overwrite: false,
                    CancellationToken.None));

            Assert.AreEqual(0, Directory.GetFiles(Path.GetDirectoryName(this.DayPath)).Length, "no day, temporary or scratch file left");
        }

        [TestMethod]
        public async Task WriteAsync_CanceledOnceASliceIsWritten_LeavesNoFile()
        {
            using CancellationTokenSource cancellation = new();

            await Assert.ThrowsExceptionAsync<OperationCanceledException>(
                () => DbnDayFile.WriteAsync(
                    this.DayPath,
                    DayFileFormats.Mbp10,
                    Datasets.GlbxMdp3,
                    Symbol,
                    October16,
                    CancelingAfter(Mbp10ReceivedAt(5, 3600), cancellation),
                    overwrite: false,
                    cancellation.Token));

            Assert.AreEqual(0, Directory.GetFiles(Path.GetDirectoryName(this.DayPath)).Length, "no day, temporary or scratch file left");
        }

        [TestMethod]
        public async Task MeasureAsync_Day_IsTheSizeOfTheFileWritten()
        {
            Mbp10RecordDbn[] records = Mbp10ReceivedAt(5, 3600, 3601, 7200);

            long measured = await DbnDayFile.MeasureAsync(DayFileFormats.Mbp10, Datasets.GlbxMdp3, Symbol, October16, ToAsync(records), CancellationToken.None);

            await DbnDayFile.WriteAsync(this.DayPath, DayFileFormats.Mbp10, Datasets.GlbxMdp3, Symbol, October16, ToAsync(records), overwrite: false, CancellationToken.None);
            Assert.AreEqual(new FileInfo(this.DayPath).Length, measured);
            Assert.AreEqual(0, Directory.GetFiles(this.directory).Length, "measuring writes nothing");
        }

        [TestMethod]
        public async Task ReadAsync_FileOfAnotherSchema_ThrowsInvalidData()
        {
            await DbnDayFile.WriteAsync(this.DayPath, DayFileFormats.Mbp10, Datasets.GlbxMdp3, Symbol, October16, ToAsync(Mbp10ReceivedAt(5)), overwrite: false, CancellationToken.None);

            await Assert.ThrowsExceptionAsync<InvalidDataException>(() => DbnDayFile.ReadAsync(this.DayPath, DayFileFormats.Mbp1, null, CancellationToken.None));
        }

        [TestMethod]
        public async Task ReadAsync_FileThatIsNoDbnPack_ThrowsInvalidData()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(this.DayPath));
            await File.WriteAllBytesAsync(this.DayPath, new byte[100]);

            await Assert.ThrowsExceptionAsync<InvalidDataException>(() => DbnDayFile.ReadAsync(this.DayPath, DayFileFormats.Mbp10, null, CancellationToken.None));
        }

        [TestMethod]
        public async Task DayFileWriteThenRead_DbnDayPath_WritesAndReadsADbnDayFile()
        {
            Mbp10RecordDbn[] records = Mbp10ReceivedAt(5, 3600);

            Assert.IsTrue(await DayFile.WriteAsync(this.DayPath, DayFileFormats.Mbp10, Datasets.GlbxMdp3, Symbol, October16, records, overwrite: false, CancellationToken.None));

            using(DbnPackReader file = await DbnPackReader.OpenAsync(this.DayPath, CancellationToken.None))
            {
                Assert.AreEqual(1, file.Index.SymbolDayCount, "a one-day DbnPack, not a zstd frame");
            }

            ArchiveTestRecords.AssertSameValues<IMbp10Record>(records, await DayFile.ReadAsync(this.DayPath, DayFileFormats.Mbp10, CancellationToken.None), Symbol);
            Assert.AreEqual(
                new FileInfo(this.DayPath).Length,
                await DayFile.MeasureAsync(DayFileFormats.Mbp10, Datasets.GlbxMdp3, Symbol, October16, records, CancellationToken.None),
                "measured as the schema's day file is written");
        }

        /// <summary>
        /// Gets fully populated 10-level records of October 16, each of an instrument id of its own, received the given seconds into the day, in that order
        /// </summary>
        private static Mbp10RecordDbn[] Mbp10ReceivedAt(params int[] seconds)
        {
            Mbp10RecordDbn[] records = Enumerable.Range(1, seconds.Length).Select(ArchiveTestRecords.CreateFullyPopulated<Mbp10RecordDbn>).ToArray();
            for(int i = 0; i < records.Length; ++i)
            {
                records[i].TsReceivedUtc = Midnight.AddSeconds(seconds[i]);
            }

            return records;
        }

        private static async IAsyncEnumerable<T> ToAsync<T>(IEnumerable<T> items, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach(T item in items)
            {
                await Task.Yield();
                cancellationToken.ThrowIfCancellationRequested();
                yield return item;
            }
        }

        /// <summary>
        /// Hands out the items, then cancels and stops, as a caller canceling a save part way does
        /// </summary>
        private static async IAsyncEnumerable<T> CancelingAfter<T>(IEnumerable<T> items, CancellationTokenSource cancellation)
        {
            await foreach(T item in ToAsync(items))
            {
                yield return item;
            }

            await cancellation.CancelAsync();
            cancellation.Token.ThrowIfCancellationRequested();
        }

        private static async IAsyncEnumerable<T> FailingAfter<T>(IEnumerable<T> items, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach(T item in ToAsync(items, cancellationToken))
            {
                yield return item;
            }

            throw new IOException("The download broke off.");
        }

        /// <summary>
        /// Writes fully populated records of a schema, received an hour apart so each is in a slice of its own, as a day file and reads them back
        /// </summary>
        private async Task AssertRoundTripsAsync<TSource, TRecord>(DayFileFormat<TSource, TRecord> format)
            where TSource : class, IRecord
            where TRecord : class, TSource, new()
        {
            TRecord[] records = Enumerable.Range(1, 3).Select(ArchiveTestRecords.CreateFullyPopulated<TRecord>).ToArray();
            for(int i = 0; i < records.Length; ++i)
            {
                typeof(TRecord).GetProperty("TsReceivedUtc").SetValue(records[i], Midnight.AddHours(13 + i));
            }

            string path = Path.Combine(this.directory, format.Schema + DbnDayFile.Extension);
            await DbnDayFile.WriteAsync(path, format, Datasets.GlbxMdp3, Symbol, October16, ToAsync(records), overwrite: false, CancellationToken.None);

            ArchiveTestRecords.AssertSameValues<TSource>(records, await DbnDayFile.ReadAsync(path, format, null, CancellationToken.None), Symbol);
        }
    }
}
