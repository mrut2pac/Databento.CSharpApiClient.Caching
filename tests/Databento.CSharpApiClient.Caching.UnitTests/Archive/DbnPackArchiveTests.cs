// Ignore Spelling: Cbbo

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Archive.DbnPack;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests.Archive
{
    /// <summary>
    /// The cache's DbnPack files: written from symbol-days with the file's identity in their index, read back as the records written,
    /// and refused when they hold another schema or disagree with their index.
    /// </summary>
    [TestClass]
    public sealed class DbnPackArchiveTests
    {
        private const string Call = "SPXW  261016C06600000";

        private const string Put = "SPXW  261016P06600000";

        private static readonly DateTime BuiltUtc = new(2026, 11, 18, 2, 15, 0, DateTimeKind.Utc);

        private static readonly DateTime October16 = new(2026, 10, 16);

        /// <summary>
        /// Seconds into the day of the records of a 1-second day: two in slice 0, one at the start of slice 1, 13:30 then 13:29 in slice 54, and the day's last second
        /// </summary>
        private static readonly int[] DaySeconds = { 5, (14 * 60) + 59, 15 * 60, (13 * 3600) + (30 * 60), (13 * 3600) + (29 * 60), (24 * 3600) - 1 };

        private string folder;

        [TestInitialize]
        public void Initialize()
        {
            this.folder = Path.Combine(Path.GetTempPath(), "DbnPackArchiveTests_" + Guid.NewGuid().ToString("N"));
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
            (string path, ArchiveIndex written) = await this.WriteAsync(
                identity,
                new ArchiveSymbolDay<ICbboRecord>(Call, October16, call),
                new ArchiveSymbolDay<ICbboRecord>(Put, October16, Array.Empty<ICbboRecord>()));

            IArchiveFileReader<CbboRecordDbn> reader = await ArchiveFileOpener.OpenAsync(path, DayFileFormats.Cbbo1Min);
            await using(reader)
            {
                Assert.AreEqual(written.ToJson(), reader.Index.ToJson());
                Assert.AreEqual(ArchiveFormat.DbnPack, reader.Index.Identity.Format);
                Assert.AreEqual(5L, reader.Index.RowCount);
                CollectionAssert.AreEqual(call.Select(record => record.ToString()).ToArray(), (await reader.ReadSymbolDayAsync(Call, October16)).Select(record => record.ToString()).ToArray());
                Assert.IsTrue((await reader.ReadSymbolDayAsync(Call, October16)).All(record => record.Symbol == Call));
                Assert.AreEqual(0, (await reader.ReadSymbolDayAsync(Put, October16)).Length);
                Assert.IsNull(await reader.ReadSymbolDayAsync(Call, October16.AddDays(1)));
                Assert.IsTrue(reader.EstimatedMemoryBytes > 0);
            }
        }

        [TestMethod]
        public void ToJson_DbnPackIdentity_NamesItsFormatAndReadsBack()
        {
            ArchiveIndex index = new(Identity(), new[] { new ArchiveIndexEntry(Call, 16, 3) });

            string json = index.ToJson();
            ArchiveIndex copy = ArchiveIndex.FromJson(json);

            StringAssert.Contains(json, "\"format\":\"dbnpack\"");
            Assert.AreEqual(ArchiveFormat.DbnPack, copy.Identity.Format);
            Assert.AreEqual(json, copy.ToJson());
            Assert.IsFalse(
                new ArchiveIndex(Identity(ArchiveFormat.Parquet), Array.Empty<ArchiveIndexEntry>()).ToJson().Contains("\"format\"", StringComparison.Ordinal),
                "a Parquet file's index is as before");
        }

        [TestMethod]
        public void FromJson_FormatOfNoBuild_Throws()
        {
            string json = new ArchiveIndex(Identity(), Array.Empty<ArchiveIndexEntry>()).ToJson().Replace("\"dbnpack\"", "\"orc\"", StringComparison.Ordinal);

            Assert.ThrowsException<InvalidDataException>(() => ArchiveIndex.FromJson(json));
        }

        [TestMethod]
        public async Task WriteAsync_IdentityOfParquet_Throws()
        {
            await using(MemoryStream stream = new())
            {
                await Assert.ThrowsExceptionAsync<ArgumentException>(
                    () => DbnPackArchive.WriteAsync(
                        stream,
                        DayFileFormats.Cbbo1Min,
                        Identity(ArchiveFormat.Parquet),
                        DbnBlockOrder.BySymbolThenDay,
                        ToAsync(Array.Empty<ArchiveSymbolDay<ICbboRecord>>()),
                        CancellationToken.None));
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
            string path = Path.Combine(this.folder, "no-identity" + DbnPackFile.Extension);
            await using(FileStream stream = File.Create(path))
            {
                await DbnPackFile.WriteAsync(stream, "not an identity", DbnPackOrder.BySymbolThenDay, DbnPackSliceLength.Day, ToAsync(Array.Empty<DbnPackDay>()), CancellationToken.None);
            }

            await Assert.ThrowsExceptionAsync<InvalidDataException>(() => ArchiveFileOpener.OpenAsync(path, DayFileFormats.Cbbo1Min));
        }

        [TestMethod]
        public async Task ReadSymbolDayAsync_IndexCountingOtherRecords_Throws()
        {
            byte[] dbn = await DayFile.EncodeDbnAsync(DayFileFormats.Cbbo1Min, CacheFixture.Opra, Call, October16, CacheFixture.CreateCbboRecords(3), CancellationToken.None);
            string path = Path.Combine(this.folder, "wrong" + DbnPackFile.Extension);
            await using(FileStream stream = File.Create(path))
            {
                int recordsOffset = DbnBlock.FindRecordsOffset(dbn);
                DbnPackDay day = new(
                    Call,
                    16,
                    DbnBlock.FromBytesAsTheyAre(dbn.AsSpan(0, recordsOffset)),
                    new[] { new DbnPackSlice(0, 4, false, DbnBlock.FromRecords(dbn.AsSpan(recordsOffset), DbnPackArchive.CbboWordTransforms)) });
                await DbnPackFile.WriteAsync(stream, DbnPackArchive.ToIdentityJson(Identity()), DbnPackOrder.BySymbolThenDay, DbnPackSliceLength.Day, ToAsync(new[] { day }), CancellationToken.None);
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

        [TestMethod]
        public async Task WriteAsync_Cbbo1SecDay_KeepsItInFifteenMinuteSlicesThatGiveBackItsExactDbn()
        {
            CbboRecordDbn[] records = Cbbo1SecReceivedAt(DaySeconds);
            (string path, _) = await this.WriteAsync(DayFileFormats.Cbbo1Sec, Identity(schema: Schema.ConsolidatedBBO1Sec), new ArchiveSymbolDay<ICbboRecord>(Call, October16, records));

            using(DbnPackReader file = await DbnPackReader.OpenAsync(path, CancellationToken.None))
            {
                Assert.AreEqual(2, file.Index.FormatVersion);
                Assert.AreEqual(DbnPackSliceLength.FifteenMinutes, file.Index.SliceLength);
                Assert.IsTrue(file.Index.TryLocate(Call, 16, out DbnPackEntry entry));
                DbnPackBlock[] blocks = file.Index.GetBlocks(entry).ToArray();
                CollectionAssert.AreEqual(
                    new[] { (int)DbnPackFile.HeaderSlice, 0, 1, 54, 95 },
                    blocks.Select(block => (int)block.SliceNumber).ToArray(),
                    "a block for each slice with records, empty slices none");
                CollectionAssert.AreEqual(new[] { 0, 2, 1, 2, 1 }, blocks.Select(block => block.RecordCount).ToArray());
                CollectionAssert.AreEqual(new[] { false, false, false, true, false }, blocks.Select(block => block.HoldsEarlierRecords).ToArray(), "13:29 kept after 13:30, in its slice");
                CollectionAssert.AreEqual(
                    await DayFile.EncodeDbnAsync(DayFileFormats.Cbbo1Sec, CacheFixture.Opra, Call, October16, records, CancellationToken.None),
                    await file.ReadDbnAsync(Call, 16, CancellationToken.None));
            }

            IArchiveFileReader<CbboRecordDbn> reader = await ArchiveFileOpener.OpenAsync(path, DayFileFormats.Cbbo1Sec);
            await using(reader)
            {
                ArchiveTestRecords.AssertSameValues<ICbboRecord>(records, await reader.ReadSymbolDayAsync(Call, October16), Call);
            }
        }

        [TestMethod]
        [DataRow(15 * 60, 30 * 60, new[] { 2 }, DisplayName = "one slice: 00:15 to 00:30")]
        [DataRow((14 * 60) + 59, 15 * 60, new[] { 0, 1 }, DisplayName = "the last second of a slice: slice 0 whole")]
        [DataRow(15 * 60, (15 * 60) + 1, new[] { 2 }, DisplayName = "the first second of a slice")]
        [DataRow(0, (15 * 60) + 1, new[] { 0, 1, 2 }, DisplayName = "across a slice edge")]
        [DataRow(13 * 3600, (13 * 3600) + (15 * 60), new int[0], DisplayName = "a slice of no records")]
        [DataRow((13 * 3600) + (30 * 60), (13 * 3600) + (31 * 60), new[] { 3, 4 }, DisplayName = "a slice whole for a minute of it")]
        [DataRow((23 * 3600) + (45 * 60), 24 * 3600, new[] { 5 }, DisplayName = "the day's last slice")]
        [DataRow(-3600, 0, new int[0], DisplayName = "before the day")]
        public async Task ReadSymbolDayAsync_RangeOfASlicedDay_ReadsOnlyTheSlicesItCovers(int startSecond, int endSecond, int[] expected)
        {
            // in order, so no slice holds a record of an earlier one: two in slice 0, one at the start of slice 1, two in slice 54, the last second
            CbboRecordDbn[] records = Cbbo1SecReceivedAt(5, (14 * 60) + 59, 15 * 60, (13 * 3600) + (30 * 60), (13 * 3600) + (44 * 60), (24 * 3600) - 1);
            (string path, _) = await this.WriteAsync(DayFileFormats.Cbbo1Sec, Identity(schema: Schema.ConsolidatedBBO1Sec), new ArchiveSymbolDay<ICbboRecord>(Call, October16, records));
            DateTime midnight = DateTime.SpecifyKind(October16, DateTimeKind.Utc);

            IArchiveFileReader<CbboRecordDbn> reader = await ArchiveFileOpener.OpenAsync(path, DayFileFormats.Cbbo1Sec);
            await using(reader)
            {
                CbboRecordDbn[] read = await reader.ReadSymbolDayAsync(Call, October16, new ArchiveTimeRange(midnight.AddSeconds(startSecond), midnight.AddSeconds(endSecond)));

                CollectionAssert.AreEqual(expected.Select(i => records[i].TsReceivedUtc).ToArray(), read.Select(record => record.TsReceivedUtc).ToArray());
            }
        }

        [TestMethod]
        public async Task ReadSymbolDayAsync_RecordKeptBehindALaterOne_IsAmongTheRecordsOfARangeEndingBeforeItsSlice()
        {
            // 00:10 arrives after 00:20 and stays in its slice, 1: a range of slice 0 alone still finds it
            CbboRecordDbn[] records = Cbbo1SecReceivedAt(5 * 60, 20 * 60, 10 * 60);
            (string path, _) = await this.WriteAsync(DayFileFormats.Cbbo1Sec, Identity(schema: Schema.ConsolidatedBBO1Sec), new ArchiveSymbolDay<ICbboRecord>(Call, October16, records));
            DateTime midnight = DateTime.SpecifyKind(October16, DateTimeKind.Utc);

            IArchiveFileReader<CbboRecordDbn> reader = await ArchiveFileOpener.OpenAsync(path, DayFileFormats.Cbbo1Sec);
            await using(reader)
            {
                CbboRecordDbn[] read = await reader.ReadSymbolDayAsync(Call, October16, new ArchiveTimeRange(midnight, midnight.AddMinutes(15)));

                CollectionAssert.AreEqual(
                    new DateTime?[] { midnight.AddMinutes(5), midnight.AddMinutes(20), midnight.AddMinutes(10) },
                    read.Select(record => record.TsReceivedUtc).ToArray(),
                    "slice 0, and slice 1 whole, which holds 00:10");
            }
        }

        [TestMethod]
        public async Task ReadSymbolDayAsync_SliceHoldingAnEarlierRecordSeveralPastTheRange_IsReadAndTheSlicesBetweenAreNot()
        {
            // slices 0, 1 and 3, then 02:00 in slice 8 and 01:00 kept after it, so slice 8 holds a record of slice 4
            CbboRecordDbn[] records = Cbbo1SecReceivedAt(5 * 60, 20 * 60, 50 * 60, 2 * 3600, 3600);
            (string path, _) = await this.WriteAsync(DayFileFormats.Cbbo1Sec, Identity(schema: Schema.ConsolidatedBBO1Sec), new ArchiveSymbolDay<ICbboRecord>(Call, October16, records));
            DateTime midnight = DateTime.SpecifyKind(October16, DateTimeKind.Utc);

            IArchiveFileReader<CbboRecordDbn> reader = await ArchiveFileOpener.OpenAsync(path, DayFileFormats.Cbbo1Sec);
            await using(reader)
            {
                CbboRecordDbn[] read = await reader.ReadSymbolDayAsync(Call, October16, new ArchiveTimeRange(midnight, midnight.AddMinutes(15)));

                CollectionAssert.AreEqual(
                    new DateTime?[] { midnight.AddMinutes(5), midnight.AddHours(2), midnight.AddHours(1) },
                    read.Select(record => record.TsReceivedUtc).ToArray(),
                    "slice 0 and slice 8, not slices 1 and 3");
            }
        }

        [TestMethod]
        public async Task WriteAsync_RecordsOutsideTheDay_GoToItsFirstSliceMarkedAndItsLastSlice()
        {
            // a record a minute before the day, one at 00:10, and one a minute after the day
            CbboRecordDbn[] records = Cbbo1SecReceivedAt(-60, 10 * 60, (24 * 3600) + 60);
            (string path, _) = await this.WriteAsync(DayFileFormats.Cbbo1Sec, Identity(schema: Schema.ConsolidatedBBO1Sec), new ArchiveSymbolDay<ICbboRecord>(Call, October16, records));
            DateTime midnight = DateTime.SpecifyKind(October16, DateTimeKind.Utc);

            using(DbnPackReader file = await DbnPackReader.OpenAsync(path, CancellationToken.None))
            {
                Assert.IsTrue(file.Index.TryLocate(Call, 16, out DbnPackEntry entry));
                DbnPackBlock[] blocks = file.Index.GetBlocks(entry).ToArray()[1..];
                CollectionAssert.AreEqual(new[] { 0, 95 }, blocks.Select(block => (int)block.SliceNumber).ToArray());
                CollectionAssert.AreEqual(new[] { 2, 1 }, blocks.Select(block => block.RecordCount).ToArray());
                CollectionAssert.AreEqual(new[] { true, false }, blocks.Select(block => block.HoldsEarlierRecords).ToArray(), "the record before the day is of an earlier slice than slice 0");
            }

            IArchiveFileReader<CbboRecordDbn> reader = await ArchiveFileOpener.OpenAsync(path, DayFileFormats.Cbbo1Sec);
            await using(reader)
            {
                Assert.AreEqual(3, (await reader.ReadSymbolDayAsync(Call, October16)).Length);
                Assert.AreEqual(0, (await reader.ReadSymbolDayAsync(Call, October16, new ArchiveTimeRange(midnight.AddHours(1), midnight.AddHours(2)))).Length, "slice 0 lies before the range");
                Assert.AreEqual(
                    2,
                    (await reader.ReadSymbolDayAsync(Call, October16, new ArchiveTimeRange(midnight.AddHours(-1), midnight.AddMinutes(1)))).Length,
                    "a range starting before the day reads slice 0");
            }
        }

        [TestMethod]
        [DataRow(1)]
        [DataRow(3)]
        [DataRow(16)]
        public async Task ReadSymbolDayAsync_SlicesDecodedAtOnceUpToTheCap_ReturnsTheRecordsInOrder(int maxSliceDecodesPerRead)
        {
            CbboRecordDbn[] records = Cbbo1SecReceivedAt(Enumerable.Range(0, 300).Select(i => i * 271).ToArray());
            (string path, _) = await this.WriteAsync(DayFileFormats.Cbbo1Sec, Identity(schema: Schema.ConsolidatedBBO1Sec), new ArchiveSymbolDay<ICbboRecord>(Call, October16, records));

            IArchiveFileReader<CbboRecordDbn> reader = await ArchiveFileOpener.OpenAsync(path, DayFileFormats.Cbbo1Sec, maxSliceDecodesPerRead);
            await using(reader)
            {
                ArchiveTestRecords.AssertSameValues<ICbboRecord>(records, await reader.ReadSymbolDayAsync(Call, October16), Call);
            }
        }

        [TestMethod]
        public async Task ReadSymbolDayAsync_Cbbo1SecDayCachedAsEmpty_ReadsAsEmptyWholeOrInPart()
        {
            (string path, _) = await this.WriteAsync(
                DayFileFormats.Cbbo1Sec,
                Identity(schema: Schema.ConsolidatedBBO1Sec),
                new ArchiveSymbolDay<ICbboRecord>(Call, October16, Array.Empty<ICbboRecord>()));
            DateTime midnight = DateTime.SpecifyKind(October16, DateTimeKind.Utc);

            IArchiveFileReader<CbboRecordDbn> reader = await ArchiveFileOpener.OpenAsync(path, DayFileFormats.Cbbo1Sec);
            await using(reader)
            {
                Assert.AreEqual(0, (await reader.ReadSymbolDayAsync(Call, October16)).Length);
                Assert.AreEqual(0, (await reader.ReadSymbolDayAsync(Call, October16, new ArchiveTimeRange(midnight.AddHours(9), midnight.AddHours(10)))).Length);
            }
        }

        [TestMethod]
        public async Task WriteAsync_Cbbo1MinDay_KeepsTheDayInOneSliceThatARangeReadsWhole()
        {
            CbboRecordDbn[] records = CacheFixture.CreateCbboRecords(4);
            (string path, _) = await this.WriteAsync(Identity(), new ArchiveSymbolDay<ICbboRecord>(Call, October16, records));
            DateTime midnight = DateTime.SpecifyKind(October16, DateTimeKind.Utc);

            using(DbnPackReader file = await DbnPackReader.OpenAsync(path, CancellationToken.None))
            {
                Assert.AreEqual(DbnPackSliceLength.Day, file.Index.SliceLength);
                Assert.IsTrue(file.Index.TryLocate(Call, 16, out DbnPackEntry entry));
                Assert.AreEqual(2, entry.BlockCount, "the header block and the day's one slice");
            }

            IArchiveFileReader<CbboRecordDbn> reader = await ArchiveFileOpener.OpenAsync(path, DayFileFormats.Cbbo1Min);
            await using(reader)
            {
                ArchiveTestRecords.AssertSameValues<ICbboRecord>(records, await reader.ReadSymbolDayAsync(Call, October16, new ArchiveTimeRange(midnight.AddHours(9), midnight.AddHours(10))), Call);
            }
        }

        [TestMethod]
        public async Task ReadSymbolDayAsync_DbnPack01File_ReadsEveryDayWholeWithOrWithoutARange()
        {
            CbboRecordDbn[] call = CacheFixture.CreateCbboRecords(5);
            byte[] dbn = await DayFile.EncodeDbnAsync(DayFileFormats.Cbbo1Min, CacheFixture.Opra, Call, October16, call, CancellationToken.None);
            byte[] emptyDbn = await DayFile.EncodeDbnAsync(DayFileFormats.Cbbo1Min, CacheFixture.Opra, Put, October16, Array.Empty<CbboRecordDbn>(), CancellationToken.None);
            string path = Path.Combine(this.folder, Identity().FileName);
            await using(FileStream stream = File.Create(path))
            {
                DbnPack01Day[] days = { new(Call, 16, 5, DbnBlock.FromDbn(dbn)), new(Put, 16, 0, DbnBlock.FromDbn(emptyDbn)) };
                await DbnPackFile.WriteDbnPack01Async(stream, DbnPackArchive.ToIdentityJson(Identity()), DbnPackOrder.BySymbolThenDay, ToAsync(days), CancellationToken.None);
            }

            DateTime midnight = DateTime.SpecifyKind(October16, DateTimeKind.Utc);
            IArchiveFileReader<CbboRecordDbn> reader = await ArchiveFileOpener.OpenAsync(path, DayFileFormats.Cbbo1Min);
            await using(reader)
            {
                Assert.AreEqual(1, ((DbnPackArchiveReader<ICbboRecord, CbboRecordDbn>)reader).FormatVersion);
                ArchiveTestRecords.AssertSameValues<ICbboRecord>(call, await reader.ReadSymbolDayAsync(Call, October16), Call);
                ArchiveTestRecords.AssertSameValues<ICbboRecord>(call, await reader.ReadSymbolDayAsync(Call, October16, new ArchiveTimeRange(midnight.AddHours(9), midnight.AddHours(10))), Call);
                Assert.AreEqual(0, (await reader.ReadSymbolDayAsync(Put, October16)).Length);
            }
        }

        [TestMethod]
        [DataRow(Schema.Statistics, DbnBlockEncodingChoice.ZstdOnly, DisplayName = "statistics: a record or a few a day, smaller in plain zstd")]
        [DataRow(Schema.Status, DbnBlockEncodingChoice.WordTransformShuffleZstd, DisplayName = "status: a few records a day, but smaller in all with its table")]
        [DataRow(Schema.ConsolidatedBBO1Min, DbnBlockEncodingChoice.WordTransformShuffleZstd)]
        [DataRow(Schema.ConsolidatedBBO1Sec, DbnBlockEncodingChoice.WordTransformShuffleZstd)]
        [DataRow("no-such-schema", DbnBlockEncodingChoice.WordTransformShuffleZstd)]
        public void GetBlockEncoding_EachSchema_GetsItsOwn(string schema, DbnBlockEncodingChoice expected)
        {
            Assert.AreEqual(expected, DbnPackArchive.GetBlockEncoding(schema));
        }

        [TestMethod]
        public void ResolveBlockEncoding_NothingSet_TakesTheSchemasOwn()
        {
            Dictionary<string, DbnBlockEncodingChoice> none = new();

            Assert.AreEqual(DbnBlockEncodingChoice.ZstdOnly, DbnPackArchive.ResolveBlockEncoding(Schema.Statistics, null, none));
            Assert.AreEqual(DbnBlockEncodingChoice.WordTransformShuffleZstd, DbnPackArchive.ResolveBlockEncoding(Schema.ConsolidatedBBO1Min, null, none));
        }

        [TestMethod]
        public void ResolveBlockEncoding_OneChoiceForAll_TakesItForEverySchema()
        {
            Dictionary<string, DbnBlockEncodingChoice> none = new();

            Assert.AreEqual(DbnBlockEncodingChoice.Smallest, DbnPackArchive.ResolveBlockEncoding(Schema.Statistics, DbnBlockEncodingChoice.Smallest, none));
            Assert.AreEqual(DbnBlockEncodingChoice.Smallest, DbnPackArchive.ResolveBlockEncoding(Schema.ConsolidatedBBO1Min, DbnBlockEncodingChoice.Smallest, none));
        }

        [TestMethod]
        public void ResolveBlockEncoding_ASchemasOverride_WinsOverTheChoiceForAll()
        {
            Dictionary<string, DbnBlockEncodingChoice> bySchema = new() { [Schema.ConsolidatedBBO1Min] = DbnBlockEncodingChoice.ZstdOnly };

            Assert.AreEqual(DbnBlockEncodingChoice.ZstdOnly, DbnPackArchive.ResolveBlockEncoding(Schema.ConsolidatedBBO1Min, DbnBlockEncodingChoice.Smallest, bySchema));
            Assert.AreEqual(DbnBlockEncodingChoice.Smallest, DbnPackArchive.ResolveBlockEncoding(Schema.ConsolidatedBBO1Sec, DbnBlockEncodingChoice.Smallest, bySchema));
        }

        [TestMethod]
        public async Task GetWordTransforms_EveryCachedSchema_NamesATransformForEachWordOfItsRecord()
        {
            // a table of another length is ignored for zigzag delta on every word, so each must fit its schema's record
            await AssertTableFitsAsync(DayFileFormats.Cbbo1Sec);
            await AssertTableFitsAsync(DayFileFormats.Cbbo1Min);
            await AssertTableFitsAsync(DayFileFormats.Bbo1Sec);
            await AssertTableFitsAsync(DayFileFormats.Bbo1Min);
            await AssertTableFitsAsync(DayFileFormats.Tcbbo);
            await AssertTableFitsAsync(DayFileFormats.Trades);
            await AssertTableFitsAsync(DayFileFormats.Mbo);
            await AssertTableFitsAsync(DayFileFormats.Mbp1);
            await AssertTableFitsAsync(DayFileFormats.Mbp10);
            await AssertTableFitsAsync(DayFileFormats.Ohlcv1Sec);
            await AssertTableFitsAsync(DayFileFormats.Ohlcv1Min);
            await AssertTableFitsAsync(DayFileFormats.Ohlcv1Hour);
            await AssertTableFitsAsync(DayFileFormats.Ohlcv1Day);
            await AssertTableFitsAsync(DayFileFormats.OhlcvEod);
            await AssertTableFitsAsync(DayFileFormats.Statistics);
            await AssertTableFitsAsync(DayFileFormats.Tbbo);
            await AssertTableFitsAsync(DayFileFormats.Imbalance);
            await AssertTableFitsAsync(DayFileFormats.Status);
        }

        [TestMethod]
        [DataRow(Schema.Tbbo, "DDZNDDZZNN")]
        [DataRow(Schema.Imbalance, "DDDZNZZNNNNNNN")]
        [DataRow(Schema.Status, "ZNNNZ")]
        public void GetWordTransforms_TbboImbalanceAndStatus_AreTheTablesMeasuredOnTheirDays(string schema, string expected)
        {
            // N none, D delta, Z zigzag delta, as docs/dbnpack-format.md writes the measured tables
            string table = string.Concat(DbnPackArchive.GetWordTransforms(schema).Select(transform => transform switch
            {
                DbnWordTransform.None => 'N',
                DbnWordTransform.Delta => 'D',
                _ => 'Z',
            }));

            Assert.IsTrue(DbnPackArchive.HasWordTransforms(schema));
            Assert.AreEqual(expected, table);
        }

        [TestMethod]
        [DataRow(Schema.ConsolidatedBBO1Sec, nameof(DbnPackSliceLength.FifteenMinutes))]
        [DataRow(Schema.Mbo, nameof(DbnPackSliceLength.FifteenMinutes))]
        [DataRow(Schema.Mbp1, nameof(DbnPackSliceLength.FifteenMinutes))]
        [DataRow(Schema.Mbp10, nameof(DbnPackSliceLength.FifteenMinutes))]
        [DataRow(Schema.ConsolidatedBBO1Min, nameof(DbnPackSliceLength.Day))]
        [DataRow(Schema.Trades, nameof(DbnPackSliceLength.Day))]
        [DataRow(Schema.Tbbo, nameof(DbnPackSliceLength.Day))]
        [DataRow(Schema.Imbalance, nameof(DbnPackSliceLength.Day))]
        [DataRow(Schema.Status, nameof(DbnPackSliceLength.Day))]
        public void GetSliceLength_Schema_IsTheLengthItsDaysAreCutInto(string schema, string expected)
        {
            Assert.AreEqual(expected, DbnPackArchive.GetSliceLength(schema).ToString());
        }

        [TestMethod]
        public async Task WriteThenOpen_OrderBookSchemas_ReadEveryValueBack()
        {
            await this.AssertRoundTripsAsync(DayFileFormats.Mbo);
            await this.AssertRoundTripsAsync(DayFileFormats.Mbp1);
            await this.AssertRoundTripsAsync(DayFileFormats.Mbp10);
        }

        [TestMethod]
        public async Task WriteThenOpen_TbboImbalanceAndStatus_ReadEveryValueBack()
        {
            await this.AssertRoundTripsAsync(DayFileFormats.Tbbo);
            await this.AssertRoundTripsAsync(DayFileFormats.Imbalance);
            await this.AssertRoundTripsAsync(DayFileFormats.Status);
        }

        [TestMethod]
        public async Task WriteAsync_CopiedDay_WritesItsBlocksAsTheyAreBesideAnEncodedDay()
        {
            CbboRecordDbn[] call = Cbbo1SecReceivedAt(DaySeconds);
            (string sourcePath, _) = await this.WriteAsync(DayFileFormats.Cbbo1Sec, Identity(schema: Schema.ConsolidatedBBO1Sec), new ArchiveSymbolDay<ICbboRecord>(Call, October16, call));
            DbnPackDay copied;
            using(DbnPackReader source = await DbnPackReader.OpenAsync(sourcePath, CancellationToken.None))
            {
                copied = await source.ReadDayAsync(Call, 16, CancellationToken.None);
            }

            ArchiveFileIdentity identity = new(CacheFixture.Opra, Schema.ConsolidatedBBO1Sec, "SPXW.OPT", 2026, 10, "UTC", BuiltUtc.AddHours(1), 0, ArchiveFormat.DbnPack);
            string path = Path.Combine(this.folder, identity.FileName);
            ArchiveIndex index;
            await using(FileStream stream = File.Create(path))
            {
                DbnPackArchiveDay<ICbboRecord>[] days =
                {
                    DbnPackArchiveDay<ICbboRecord>.Copied(Call, October16, copied, DbnPackSliceLength.FifteenMinutes),
                    DbnPackArchiveDay<ICbboRecord>.Encoded(new ArchiveSymbolDay<ICbboRecord>(Put, October16, Cbbo1SecReceivedAt(60))),
                };
                index = await DbnPackArchive.WriteAsync(
                    stream,
                    DayFileFormats.Cbbo1Sec,
                    identity,
                    DbnBlockOrder.BySymbolThenDay,
                    DbnBlock.CompressionLevel,
                    DbnBlockEncodingChoice.Smallest,
                    ToAsync(days),
                    CancellationToken.None);
            }

            CollectionAssert.AreEqual(new[] { (Call, 16, call.Length), (Put, 16, 1) }, index.Entries.Select(entry => (entry.Symbol, entry.Day, entry.RecordCount)).ToArray());
            using(DbnPackReader written = await DbnPackReader.OpenAsync(path, CancellationToken.None))
            {
                DbnPackDay read = await written.ReadDayAsync(Call, 16, CancellationToken.None);
                CollectionAssert.AreEqual(copied.HeaderBlock.ToArray(), read.HeaderBlock.ToArray());
                CollectionAssert.AreEqual(copied.Slices.Select(slice => Convert.ToHexString(slice.Block.Span)).ToArray(), read.Slices.Select(slice => Convert.ToHexString(slice.Block.Span)).ToArray());
            }

            await using(DbnPackArchiveReader<ICbboRecord, CbboRecordDbn> reader = await DbnPackArchiveReader<ICbboRecord, CbboRecordDbn>.OpenAsync(path, DayFileFormats.Cbbo1Sec, 1))
            {
                CollectionAssert.AreEqual(call.Select(record => record.TsReceivedUtc).ToArray(), (await reader.ReadSymbolDayAsync(Call, October16)).Select(record => record.TsReceivedUtc).ToArray());
            }
        }

        [TestMethod]
        public async Task WriteAsync_CopiedDayOfAnotherSliceLength_Throws()
        {
            CbboRecordDbn[] records = CacheFixture.CreateCbboRecords(2);
            byte[] dbn = await DayFile.EncodeDbnAsync(DayFileFormats.Cbbo1Min, CacheFixture.Opra, Call, October16, records, CancellationToken.None);
            DbnPackDay day = DbnPackArchive.SliceDay(DayFileFormats.Cbbo1Min, Call, October16, records, dbn, DbnPackSliceLength.Day);
            DbnPackArchiveDay<ICbboRecord>[] days = { DbnPackArchiveDay<ICbboRecord>.Copied(Call, October16, day, DbnPackSliceLength.Day) };

            await using(MemoryStream stream = new())
            {
                // a whole day's one slice, numbered 0, would read as its first 15 minutes alone
                await Assert.ThrowsExceptionAsync<ArgumentException>(
                    () => DbnPackArchive.WriteAsync(
                        stream,
                        DayFileFormats.Cbbo1Sec,
                        Identity(schema: Schema.ConsolidatedBBO1Sec),
                        DbnBlockOrder.BySymbolThenDay,
                        DbnBlock.CompressionLevel,
                        DbnBlockEncodingChoice.Smallest,
                        ToAsync(days),
                        CancellationToken.None));
            }
        }

        [TestMethod]
        public async Task EncodeDayAsync_MoreRecordsThanEncodedAtOnce_GivesTheBlocksOfOneEncode()
        {
            // a day past what one buffer holds is encoded several whole slices at a time: slice 0, slice 1 alone as it holds more records than that, then slices 5 and 10 together
            CbboRecordDbn[] records = Cbbo1SecReceivedAt(10, 20, 1000, 1010, 1020, 5000, 4400, 9000);
            byte[] dbn = await DayFile.EncodeDbnAsync(DayFileFormats.Cbbo1Sec, CacheFixture.Opra, Call, October16, records, CancellationToken.None);
            DbnPackDay encodedWhole = DbnPackArchive.SliceDay(DayFileFormats.Cbbo1Sec, Call, October16, records, dbn, DbnPackSliceLength.FifteenMinutes);

            DbnPackDay encodedInParts = await DbnPackArchive.EncodeDayAsync(
                DayFileFormats.Cbbo1Sec,
                CacheFixture.Opra,
                Call,
                October16,
                records,
                DbnPackSliceLength.FifteenMinutes,
                DbnBlock.CompressionLevel,
                DbnBlockEncodingChoice.WordTransformShuffleZstd,
                CancellationToken.None,
                maxRecordsEncodedAtOnce: 4);

            CollectionAssert.AreEqual(encodedWhole.HeaderBlock.ToArray(), encodedInParts.HeaderBlock.ToArray());
            CollectionAssert.AreEqual(new[] { 0, 1, 5, 10 }, encodedInParts.Slices.Select(slice => slice.SliceNumber).ToArray());
            CollectionAssert.AreEqual(new[] { false, false, true, false }, encodedInParts.Slices.Select(slice => slice.HoldsEarlierRecords).ToArray());
            Assert.AreEqual(encodedWhole.Slices.Count, encodedInParts.Slices.Count);
            for(int i = 0; i < encodedWhole.Slices.Count; ++i)
            {
                Assert.AreEqual(encodedWhole.Slices[i].RecordCount, encodedInParts.Slices[i].RecordCount);
                CollectionAssert.AreEqual(encodedWhole.Slices[i].Block.ToArray(), encodedInParts.Slices[i].Block.ToArray(), Invariant($"slice {i}"));
            }
        }

        [TestMethod]
        [DataRow("as written", true)]
        [DataRow("a slice in plain zstd", true)]
        [DataRow("the header block in another encoding", false)]
        [DataRow("a header of another DBN version", false)]
        [DataRow("a slice in encoding 1", false)]
        public async Task IsAsWrittenNow_DayBlocks_TellsWhetherCompactionWritesThemSoToday(string blocks, bool expected)
        {
            CbboRecordDbn[] records = Cbbo1SecReceivedAt(DaySeconds);
            byte[] dbn = await DayFile.EncodeDbnAsync(DayFileFormats.Cbbo1Sec, CacheFixture.Opra, Call, October16, records, CancellationToken.None);
            DbnPackDay day = DbnPackArchive.SliceDay(DayFileFormats.Cbbo1Sec, Call, October16, records, dbn, DbnPackSliceLength.FifteenMinutes);
            List<DbnPackSlice> slices = day.Slices.ToList();
            switch(blocks)
            {
                case "a slice in plain zstd":
                    slices[1] = slices[1] with { Block = DbnBlock.FromBytesAsTheyAre(DbnBlock.Decode(slices[1].Block.Span)) };
                    day = day with { Slices = slices };
                    break;
                case "the header block in another encoding":
                    day = day with { HeaderBlock = WithEncoding(day.HeaderBlock, DbnBlockEncoding.DeltaShuffleZstd) };
                    break;
                case "a header of another DBN version":
                    byte[] header = DbnBlock.Decode(day.HeaderBlock.Span);
                    header[3] = DayFile.DbnVersion - 1;
                    day = day with { HeaderBlock = DbnBlock.FromBytesAsTheyAre(header) };
                    break;
                case "a slice in encoding 1":
                    slices[1] = slices[1] with { Block = WithEncoding(slices[1].Block, DbnBlockEncoding.DeltaShuffleZstd) };
                    day = day with { Slices = slices };
                    break;
            }

            Assert.AreEqual(expected, DbnPackArchive.IsAsWrittenNow(day));
        }

        private static byte[] WithEncoding(ReadOnlyMemory<byte> block, DbnBlockEncoding encoding)
        {
            byte[] bytes = block.ToArray();
            bytes[0] = (byte)encoding;
            return bytes;
        }

        private static async Task AssertTableFitsAsync<TSource, TRecord>(DayFileFormat<TSource, TRecord> format)
            where TSource : class, IRecord
            where TRecord : class, TSource, new()
        {
            TRecord[] records = { ArchiveTestRecords.CreateFullyPopulated<TRecord>(1) };
            byte[] dbn = await DayFile.EncodeDbnAsync(format, CacheFixture.Opra, Call, October16, records, CancellationToken.None);

            int wordCount = dbn[DbnBlock.FindRecordsOffset(dbn)] * 4 / 8;
            Assert.AreEqual(wordCount, DbnPackArchive.GetWordTransforms(format.Schema).Length, format.Schema);
        }

        /// <summary>
        /// Gets invented 1-second CBBO records of October 16, received the given seconds into the day, in that order
        /// </summary>
        private static CbboRecordDbn[] Cbbo1SecReceivedAt(params int[] seconds)
        {
            CbboRecordDbn[] records = CacheFixture.CreateCbboRecords(seconds.Length);
            for(int i = 0; i < records.Length; ++i)
            {
                typeof(CbboRecordDbn).GetProperty(nameof(IRecord.RecordType)).SetValue(records[i], RType.Cbbo1S);
                records[i].TsReceivedUtc = DateTime.SpecifyKind(October16, DateTimeKind.Utc).AddSeconds(seconds[i]);
            }

            return records;
        }

        private static ArchiveFileIdentity Identity(ArchiveFormat format = ArchiveFormat.DbnPack, string schema = CacheFixture.Cbbo)
        {
            return new ArchiveFileIdentity(CacheFixture.Opra, schema, "SPXW.OPT", 2026, 10, "UTC", BuiltUtc, 0, format);
        }

        private static async IAsyncEnumerable<T> ToAsync<T>(IEnumerable<T> items)
        {
            foreach(T item in items)
            {
                await Task.Yield();
                yield return item;
            }
        }

        private Task<(string Path, ArchiveIndex Index)> WriteAsync(ArchiveFileIdentity identity, params ArchiveSymbolDay<ICbboRecord>[] symbolDays)
        {
            return this.WriteAsync(DayFileFormats.Cbbo1Min, identity, symbolDays);
        }

        /// <summary>
        /// Writes fully populated records of a schema, received an hour apart so each is in a slice of its own, as a DbnPack file and reads them back
        /// </summary>
        private async Task AssertRoundTripsAsync<TSource, TRecord>(DayFileFormat<TSource, TRecord> format)
            where TSource : class, IRecord
            where TRecord : class, TSource, new()
        {
            TRecord[] records = Enumerable.Range(1, 3).Select(ArchiveTestRecords.CreateFullyPopulated<TRecord>).ToArray();
            for(int i = 0; i < records.Length; ++i)
            {
                typeof(TRecord).GetProperty("TsReceivedUtc").SetValue(records[i], DateTime.SpecifyKind(October16, DateTimeKind.Utc).AddHours(13 + i));
            }

            ArchiveFileIdentity identity = new(CacheFixture.Opra, format.Schema, "SPXW.OPT", 2026, 10, "UTC", BuiltUtc, 0, ArchiveFormat.DbnPack);
            string path = Path.Combine(this.folder, identity.FileName);
            await using(FileStream stream = File.Create(path))
            {
                ArchiveSymbolDay<TSource>[] symbolDays = { new(Call, October16, records.Cast<TSource>().ToArray()) };
                await DbnPackArchive.WriteAsync(stream, format, identity, DbnBlockOrder.BySymbolThenDay, ToAsync(symbolDays), CancellationToken.None);
            }

            IArchiveFileReader<TRecord> reader = await ArchiveFileOpener.OpenAsync(path, format);
            await using(reader)
            {
                ArchiveTestRecords.AssertSameValues<TSource>(records, await reader.ReadSymbolDayAsync(Call, October16), Call);
            }
        }

        private async Task<(string Path, ArchiveIndex Index)> WriteAsync(
            DayFileFormat<ICbboRecord, CbboRecordDbn> dayFileFormat,
            ArchiveFileIdentity identity,
            params ArchiveSymbolDay<ICbboRecord>[] symbolDays)
        {
            string path = Path.Combine(this.folder, identity.FileName);
            await using(FileStream stream = File.Create(path))
            {
                ArchiveIndex index = await DbnPackArchive.WriteAsync(stream, dayFileFormat, identity, DbnBlockOrder.BySymbolThenDay, ToAsync(symbolDays), CancellationToken.None);
                return (path, index);
            }
        }
    }
}
