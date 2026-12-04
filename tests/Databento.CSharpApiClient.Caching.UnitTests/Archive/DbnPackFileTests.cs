// Ignore Spelling: Cbbo

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Archive.DbnPack;
using Databento.CSharpApiClient.Caching.Cache;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZstdSharp;

namespace Databento.CSharpApiClient.Caching.UnitTests.Archive
{
    /// <summary>
    /// A DbnPack file holds each symbol-day as blocks, found through its index: a <c>DBNPK02</c> file a header block and a block per slice
    /// with records, a <c>DBNPK01</c> file one block a day. A read returns the exact DBN of the day file the blocks were made from, a read of
    /// slices only those slices, and the index keeps the writer's metadata, block order and slice length.
    /// </summary>
    [TestClass]
    public sealed class DbnPackFileTests
    {
        private const string Call = "SPXW  261016C06600000";

        private const string Put = "SPXW  261016P06600000";

        private string folder;

        [TestInitialize]
        public void Initialize()
        {
            this.folder = Path.Combine(Path.GetTempPath(), "dbnpack-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(this.folder);
        }

        [TestCleanup]
        public void Cleanup()
        {
            Directory.Delete(this.folder, recursive: true);
        }

        [TestMethod]
        [DataRow((byte)DbnPackOrder.ByDayThenSymbol)]
        [DataRow((byte)DbnPackOrder.BySymbolThenDay)]
        public async Task ReadDbnAsync_EveryDayOfASlicedFile_ReturnsItsDayFilesExactDbn(byte orderValue)
        {
            DbnPackOrder order = (DbnPackOrder)orderValue;
            Dictionary<(string Symbol, int Day), (byte[] Dbn, int[] Slices)> days = new()
            {
                [(Put, 16)] = (await this.EncodeDayAsync(Put, 16, 4), new[] { 0, 0, 5, 95 }),
                [(Call, 16)] = (await this.EncodeDayAsync(Call, 16, 5), new[] { 3, 3, 3, 3, 3 }),
                [(Call, 15)] = (await this.EncodeDayAsync(Call, 15, 3), new[] { 1, 2, 2 }),
                [(Call, 19)] = (await this.EncodeDayAsync(Call, 19, 0), Array.Empty<int>()),
            };
            string path = await this.WriteFileAsync(
                days.ToDictionary(day => day.Key, day => Slice(day.Key.Symbol, day.Key.Day, day.Value.Dbn, day.Value.Slices)),
                order,
                "{\"what\": \"a test file\"}");

            using(DbnPackReader reader = await DbnPackReader.OpenAsync(path, CancellationToken.None))
            {
                Assert.AreEqual(2, reader.Index.FormatVersion);
                Assert.AreEqual(4, reader.Index.SymbolDayCount);
                Assert.AreEqual("{\"what\": \"a test file\"}", reader.Index.Metadata);
                Assert.AreEqual(order, reader.Index.Order);
                Assert.AreEqual(DbnPackSliceLength.FifteenMinutes, reader.Index.SliceLength);
                foreach(KeyValuePair<(string Symbol, int Day), (byte[] Dbn, int[] Slices)> day in days)
                {
                    CollectionAssert.AreEqual(day.Value.Dbn, await reader.ReadDbnAsync(day.Key.Symbol, day.Key.Day, CancellationToken.None), Invariant($"{day.Key.Symbol} {day.Key.Day}"));
                    Assert.IsTrue(reader.Index.TryLocate(day.Key.Symbol, day.Key.Day, out DbnPackEntry entry));
                    Assert.AreEqual(day.Value.Slices.Length, entry.RecordCount);
                    CollectionAssert.AreEqual(
                        new[] { (int)DbnPackFile.HeaderSlice }.Concat(day.Value.Slices.Distinct()).ToArray(),
                        reader.Index.GetBlocks(entry).ToArray().Select(block => (int)block.SliceNumber).ToArray(),
                        "a header block, then a block for each slice with records");
                }

                Assert.IsNull(await reader.ReadDbnAsync(Put, 15, CancellationToken.None));
                Assert.IsNull(await reader.ReadDbnAsync("SPXW  261016C06700000", 16, CancellationToken.None));
            }
        }

        [TestMethod]
        public async Task ReadBlocksAsync_SlicesAskedFor_ReadsThemAndLaterOnesHoldingEarlierRecords()
        {
            byte[] dbn = await this.EncodeDayAsync(Call, 16, 6);
            DbnPackDay day = Slice(Call, 16, dbn, new[] { 0, 3, 4, 7, 7, 9 }, earlierRecordsIn: new[] { 7 });
            string path = await this.WriteFileAsync(new Dictionary<(string, int), DbnPackDay> { [(Call, 16)] = day });

            using(DbnPackReader reader = await DbnPackReader.OpenAsync(path, CancellationToken.None))
            {
                DbnPackDayBlocks read = await reader.ReadBlocksAsync(Call, 16, 3, 4, CancellationToken.None);

                Assert.AreEqual(4, read.RecordCount, "slices 3 and 4, and slice 7, which holds a record of an earlier slice");
                CollectionAssert.AreEqual(Records(dbn, 1, 4), read.SliceBlocks.SelectMany(block => DbnBlock.Decode(block.Span)).ToArray());
                CollectionAssert.AreEqual(dbn[..DbnBlock.FindRecordsOffset(dbn)], DbnBlock.Decode(read.HeaderBlock.Span));

                DbnPackDayBlocks header = await reader.ReadBlocksAsync(Call, 16, 8, 7, CancellationToken.None);
                Assert.AreEqual(0, header.SliceBlocks.Count, "no slice asked for, and none after it holds earlier records");
                Assert.AreEqual(0, header.RecordCount);

                DbnPackDayBlocks last = await reader.ReadBlocksAsync(Call, 16, 9, 95, CancellationToken.None);
                CollectionAssert.AreEqual(Records(dbn, 5, 1), DbnBlock.Decode(last.SliceBlocks.Single().Span));
            }
        }

        [TestMethod]
        public async Task ReadDayAsync_DayOfASlicedFile_GivesItsBlocksAsWritten()
        {
            DbnPackDay call = Slice(Call, 16, await this.EncodeDayAsync(Call, 16, 6), new[] { 0, 3, 4, 7, 7, 9 }, earlierRecordsIn: new[] { 7 });
            DbnPackDay put = Slice(Put, 16, await this.EncodeDayAsync(Put, 16, 1), new[] { 0 });
            string path = await this.WriteFileAsync(new Dictionary<(string, int), DbnPackDay> { [(Call, 16)] = call, [(Put, 16)] = put });

            using(DbnPackReader reader = await DbnPackReader.OpenAsync(path, CancellationToken.None))
            {
                DbnPackDay read = await reader.ReadDayAsync(Call, 16, CancellationToken.None);

                Assert.AreEqual(Call, read.Symbol);
                Assert.AreEqual(16, read.Day);
                CollectionAssert.AreEqual(call.HeaderBlock.ToArray(), read.HeaderBlock.ToArray());
                CollectionAssert.AreEqual(Describe(call), Describe(read), "each slice's number, record count, flag and bytes");
                Assert.IsNull(await reader.ReadDayAsync(Call, 15, CancellationToken.None));
            }
        }

        [TestMethod]
        public async Task ReadDayAsync_DbnPack01File_Throws()
        {
            string path = await this.WriteFile01Async(new Dictionary<(string, int), byte[]> { [(Call, 16)] = await this.EncodeDayAsync(Call, 16, 2) });

            using(DbnPackReader reader = await DbnPackReader.OpenAsync(path, CancellationToken.None))
            {
                await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => reader.ReadDayAsync(Call, 16, CancellationToken.None), "a DBNPK01 day is one block, with no slices to give");
            }
        }

        [TestMethod]
        [DataRow((byte)DbnPackOrder.ByDayThenSymbol)]
        [DataRow((byte)DbnPackOrder.BySymbolThenDay)]
        public async Task ReadDbnAsync_EveryDayOfADbnPack01File_ReturnsItsDayFilesDbn(byte orderValue)
        {
            DbnPackOrder order = (DbnPackOrder)orderValue;
            Dictionary<(string Symbol, int Day), byte[]> days = new()
            {
                [(Put, 16)] = await this.EncodeDayAsync(Put, 16, 4),
                [(Call, 16)] = await this.EncodeDayAsync(Call, 16, 5),
                [(Call, 15)] = await this.EncodeDayAsync(Call, 15, 2),
                [(Call, 19)] = await this.EncodeDayAsync(Call, 19, 0),
            };
            string path = await this.WriteFile01Async(days, order, "{\"what\": \"a test file\"}");

            using(DbnPackReader reader = await DbnPackReader.OpenAsync(path, CancellationToken.None))
            {
                Assert.AreEqual(1, reader.Index.FormatVersion);
                Assert.AreEqual(4, reader.Index.SymbolDayCount);
                Assert.AreEqual("{\"what\": \"a test file\"}", reader.Index.Metadata);
                Assert.AreEqual(order, reader.Index.Order);
                Assert.AreEqual(DbnPackSliceLength.Day, reader.Index.SliceLength);
                foreach(KeyValuePair<(string Symbol, int Day), byte[]> day in days)
                {
                    CollectionAssert.AreEqual(day.Value, await reader.ReadDbnAsync(day.Key.Symbol, day.Key.Day, CancellationToken.None), Invariant($"{day.Key.Symbol} {day.Key.Day}"));
                }

                Assert.IsNull(await reader.ReadDbnAsync(Put, 15, CancellationToken.None));
            }
        }

        [TestMethod]
        [DataRow(1)]
        [DataRow(2)]
        public async Task ListByOffset_FileOfBothOrders_ListsTheBlocksAsWritten(int formatVersion)
        {
            Dictionary<(string Symbol, int Day), byte[]> days = new()
            {
                [(Put, 15)] = await this.EncodeDayAsync(Put, 15, 1),
                [(Call, 16)] = await this.EncodeDayAsync(Call, 16, 1),
                [(Call, 15)] = await this.EncodeDayAsync(Call, 15, 1),
            };

            using(DbnPackReader byDay = await DbnPackReader.OpenAsync(await this.WriteEitherAsync(formatVersion, days, DbnPackOrder.ByDayThenSymbol), CancellationToken.None))
            {
                CollectionAssert.AreEqual(new[] { (Call, 15), (Put, 15), (Call, 16) }, byDay.Index.ListByOffset().Select(entry => (entry.Symbol, (int)entry.Entry.Day)).ToArray());
            }

            using(DbnPackReader bySymbol = await DbnPackReader.OpenAsync(await this.WriteEitherAsync(formatVersion, days, DbnPackOrder.BySymbolThenDay), CancellationToken.None))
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
                days[(Call, day)] = await this.EncodeDayAsync(Call, day, day);
            }

            string path = await this.WriteFileAsync(
                days.ToDictionary(day => day.Key, day => Slice(day.Key.Symbol, day.Key.Day, day.Value, Enumerable.Range(0, day.Key.Day).Select(r => r / 3).ToArray())));

            using(DbnPackReader reader = await DbnPackReader.OpenAsync(path, CancellationToken.None))
            {
                byte[][] read = await Task.WhenAll(Enumerable.Range(0, 200).Select(i => Task.Run(() => reader.ReadDbnAsync(Call, (i % 20) + 1, CancellationToken.None))));
                for(int i = 0; i < read.Length; ++i)
                {
                    CollectionAssert.AreEqual(days[(Call, (i % 20) + 1)], read[i]);
                }
            }
        }

        [TestMethod]
        public async Task ReadDbnAsync_ReaderDisposed_Throws()
        {
            string path = await this.WriteFileAsync(new Dictionary<(string, int), DbnPackDay> { [(Call, 16)] = Slice(Call, 16, await this.EncodeDayAsync(Call, 16, 1), new[] { 0 }) });
            DbnPackReader reader = await DbnPackReader.OpenAsync(path, CancellationToken.None);
            reader.Dispose();

            await Assert.ThrowsExceptionAsync<ObjectDisposedException>(() => reader.ReadDbnAsync(Call, 16, CancellationToken.None));
        }

        [TestMethod]
        [DataRow((byte)DbnPackOrder.ByDayThenSymbol, Call, 16, Put, 15)]
        [DataRow((byte)DbnPackOrder.BySymbolThenDay, Put, 15, Call, 16)]
        [DataRow((byte)DbnPackOrder.BySymbolThenDay, Call, 16, Call, 16)]
        public async Task WriteAsync_DaysOutOfOrderOrTwice_Throws(byte orderValue, string firstSymbol, int firstDay, string secondSymbol, int secondDay)
        {
            DbnPackOrder order = (DbnPackOrder)orderValue;
            byte[] dbn = await this.EncodeDayAsync(Call, 16, 1);
            DbnPackDay[] days = { Slice(firstSymbol, firstDay, dbn, new[] { 0 }), Slice(secondSymbol, secondDay, dbn, new[] { 0 }) };
            DbnPack01Day[] days01 = { new(firstSymbol, firstDay, 1, DbnBlock.FromDbn(dbn)), new(secondSymbol, secondDay, 1, DbnBlock.FromDbn(dbn)) };

            await using(MemoryStream stream = new())
            {
                await Assert.ThrowsExceptionAsync<ArgumentException>(() => DbnPackFile.WriteAsync(stream, "metadata", order, DbnPackSliceLength.FifteenMinutes, ToAsync(days), CancellationToken.None));
                await Assert.ThrowsExceptionAsync<ArgumentException>(() => DbnPackFile.WriteDbnPack01Async(stream, "metadata", order, ToAsync(days01), CancellationToken.None));
            }
        }

        [TestMethod]
        [DataRow(new[] { 2, 1 }, (byte)DbnPackSliceLength.FifteenMinutes, 1, DisplayName = "slices out of order")]
        [DataRow(new[] { 1, 1 }, (byte)DbnPackSliceLength.FifteenMinutes, 1, DisplayName = "a slice twice")]
        [DataRow(new[] { 96 }, (byte)DbnPackSliceLength.FifteenMinutes, 1, DisplayName = "a slice past the day's last")]
        [DataRow(new[] { 24 }, (byte)DbnPackSliceLength.Hour, 1, DisplayName = "a slice past the last hour")]
        [DataRow(new[] { 1 }, (byte)DbnPackSliceLength.FifteenMinutes, 0, DisplayName = "a slice of no records")]
        public async Task WriteAsync_SliceOutOfPlace_Throws(int[] sliceNumbers, byte sliceLengthValue, int recordCount)
        {
            byte[] block = DbnBlock.FromRecords(Records(await this.EncodeDayAsync(Call, 16, 1), 0, 1), DbnPackArchive.CbboWordTransforms);
            DbnPackSlice[] slices = sliceNumbers.Select(slice => new DbnPackSlice(slice, recordCount, false, block)).ToArray();
            DbnPackDay[] days = { new(Call, 16, DbnBlock.FromBytesAsTheyAre(new byte[] { 1 }), slices) };

            await using(MemoryStream stream = new())
            {
                await Assert.ThrowsExceptionAsync<ArgumentException>(
                    () => DbnPackFile.WriteAsync(stream, "metadata", DbnPackOrder.BySymbolThenDay, (DbnPackSliceLength)sliceLengthValue, ToAsync(days), CancellationToken.None));
            }
        }

        [TestMethod]
        public void Magic_IsTheVersionedNameAndEndsTheTrailer()
        {
            CollectionAssert.AreEqual("DBNPK01"u8.ToArray(), DbnPackFile.Magic01);
            CollectionAssert.AreEqual("DBNPK02"u8.ToArray(), DbnPackFile.Magic02);
            Assert.AreEqual(sizeof(long) + sizeof(int) + DbnPackFile.MagicLength, DbnPackFile.TrailerLength);
            Assert.AreEqual(10, DbnPackFile.Entry02Length);
        }

        [TestMethod]
        [DataRow((byte)DbnPackSliceLength.Day, 1)]
        [DataRow((byte)DbnPackSliceLength.Hour, 24)]
        [DataRow((byte)DbnPackSliceLength.ThirtyMinutes, 48)]
        [DataRow((byte)DbnPackSliceLength.FifteenMinutes, 96)]
        public void GetSliceCount_EachLength_DividesTheDay(byte sliceLengthValue, int sliceCount)
        {
            DbnPackSliceLength sliceLength = (DbnPackSliceLength)sliceLengthValue;

            Assert.AreEqual(sliceCount, DbnPackSliceLengths.GetSliceCount(sliceLength));
            Assert.AreEqual(TimeSpan.FromDays(1), DbnPackSliceLengths.GetDuration(sliceLength) * sliceCount);
            Assert.IsTrue(sliceCount < DbnPackFile.HeaderSlice, "the header block's slice number is past every slice");
        }

        [TestMethod]
        [DataRow(1)]
        [DataRow(2)]
        public async Task OpenAsync_TrailerCut_Throws(int formatVersion)
        {
            string path = await this.WriteEitherAsync(formatVersion, new Dictionary<(string, int), byte[]> { [(Call, 16)] = await this.EncodeDayAsync(Call, 16, 3) });
            byte[] fileBytes = File.ReadAllBytes(path);
            File.WriteAllBytes(path, fileBytes[..^1]);

            await Assert.ThrowsExceptionAsync<InvalidDataException>(() => DbnPackReader.OpenAsync(path, CancellationToken.None));
        }

        [TestMethod]
        [DataRow("DBNPK03", "DBNPK03", DisplayName = "a newer version")]
        [DataRow("DBNPK01", "DBNPK02", DisplayName = "a version 1 start and a version 2 end")]
        [DataRow("DBNPK02", "DBNPK01", DisplayName = "a version 2 start and a version 1 end")]
        public async Task OpenAsync_MagicOfNoVersionOrOfTwo_Throws(string leading, string trailing)
        {
            string path = await this.WriteEitherAsync(2, new Dictionary<(string, int), byte[]> { [(Call, 16)] = await this.EncodeDayAsync(Call, 16, 3) });
            byte[] fileBytes = File.ReadAllBytes(path);
            Encoding.ASCII.GetBytes(leading).CopyTo(fileBytes, 0);
            Encoding.ASCII.GetBytes(trailing).CopyTo(fileBytes, fileBytes.Length - DbnPackFile.MagicLength);
            File.WriteAllBytes(path, fileBytes);

            await Assert.ThrowsExceptionAsync<InvalidDataException>(() => DbnPackReader.OpenAsync(path, CancellationToken.None));
        }

        [TestMethod]
        [DataRow("leading magic", DisplayName = "a leading magic of no DbnPack file")]
        [DataRow("index cut", DisplayName = "an index cut short")]
        [DataRow("order", DisplayName = "an order of no build")]
        [DataRow("metadata length", DisplayName = "a metadata length past the index")]
        [DataRow("negative offset", DisplayName = "a block before the magic")]
        [DataRow("offset past blocks", DisplayName = "a block in the index")]
        [DataRow("negative length", DisplayName = "a negative block length")]
        [DataRow("duplicate", DisplayName = "a symbol-day listed twice")]
        public async Task OpenAsync_DbnPack01IndexOrMagicCorrupt_ThrowsInvalidData(string corruption)
        {
            string path = await this.WriteFile01Async(new Dictionary<(string, int), byte[]>
            {
                [(Call, 15)] = await this.EncodeDayAsync(Call, 15, 2),
                [(Call, 16)] = await this.EncodeDayAsync(Call, 16, 3),
            }, metadata: "m");
            byte[] fileBytes = File.ReadAllBytes(path);
            long indexOffset = BitConverter.ToInt64(fileBytes, fileBytes.Length - DbnPackFile.TrailerLength);
            int indexLength = BitConverter.ToInt32(fileBytes, fileBytes.Length - DbnPackFile.TrailerLength + sizeof(long));

            // the index: metadata length (4), "m", order (1), symbol count (4), symbol length (2) and symbol, day count (4), then the days
            int order = (int)indexOffset + 4 + 1;
            int firstDay = order + 1 + 4 + 2 + Call.Length + 4;
            switch(corruption)
            {
                case "leading magic":
                    fileBytes[0] ^= 0xFF;
                    break;
                case "index cut":
                    // the trailer moved up over the index's last bytes, which then end inside a day
                    byte[] trailer = fileBytes[^DbnPackFile.TrailerLength..];
                    BitConverter.GetBytes(indexLength - 5).CopyTo(trailer, sizeof(long));
                    fileBytes = fileBytes[..^(DbnPackFile.TrailerLength + 5)].Concat(trailer).ToArray();
                    break;
                case "order":
                    fileBytes[order] = 9;
                    break;
                case "metadata length":
                    BitConverter.GetBytes(int.MaxValue).CopyTo(fileBytes, (int)indexOffset);
                    break;
                case "negative offset":
                    BitConverter.GetBytes(-1L).CopyTo(fileBytes, firstDay + 1);
                    break;
                case "offset past blocks":
                    BitConverter.GetBytes(indexOffset).CopyTo(fileBytes, firstDay + 1);
                    break;
                case "negative length":
                    BitConverter.GetBytes(-1).CopyTo(fileBytes, firstDay + 1 + 8);
                    break;
                default:
                    // the second day made the first's
                    fileBytes[firstDay + 17] = fileBytes[firstDay];
                    break;
            }

            File.WriteAllBytes(path, fileBytes);

            await Assert.ThrowsExceptionAsync<InvalidDataException>(() => DbnPackReader.OpenAsync(path, CancellationToken.None));
        }

        [TestMethod]
        [DataRow("slice length", DisplayName = "a slice length of no build")]
        [DataRow("reserved bit", DisplayName = "an entry's reserved bit set")]
        [DataRow("no header", DisplayName = "a day starting with a slice")]
        [DataRow("header records", DisplayName = "a header block of records")]
        [DataRow("header flag", DisplayName = "a header block holding earlier records")]
        [DataRow("slice past day", DisplayName = "a slice past the day's last")]
        [DataRow("slices out of order", DisplayName = "slices out of order")]
        [DataRow("empty slice", DisplayName = "a slice of no records")]
        [DataRow("day zero", DisplayName = "day 0")]
        [DataRow("block length", DisplayName = "block lengths that do not reach the index")]
        [DataRow("zero length", DisplayName = "a block of no bytes")]
        [DataRow("block count", DisplayName = "more blocks than the index holds")]
        [DataRow("day out of order", DisplayName = "a symbol's days out of order")]
        public async Task OpenAsync_DbnPack02EntryCorrupt_ThrowsInvalidData(string corruption)
        {
            string path = await this.WriteFileAsync(new Dictionary<(string, int), DbnPackDay>
            {
                [(Call, 15)] = Slice(Call, 15, await this.EncodeDayAsync(Call, 15, 1), new[] { 4 }),
                [(Call, 16)] = Slice(Call, 16, await this.EncodeDayAsync(Call, 16, 3), new[] { 1, 1, 2 }),
            }, DbnPackOrder.BySymbolThenDay, "m");
            byte[] fileBytes = File.ReadAllBytes(path);
            long indexOffset = BitConverter.ToInt64(fileBytes, fileBytes.Length - DbnPackFile.TrailerLength);

            // the index: metadata length (4), "m", order (1), slice length (1), symbol count (4), symbol length (2) and symbol, block count
            // (4), then 10-byte entries: day 15's header and slice 4, day 16's header and slices 1 and 2
            int sliceLength = (int)indexOffset + 4 + 1 + 1;
            int blockCount = sliceLength + 1 + 4 + 2 + Call.Length;
            int entries = blockCount + 4;
            int day16Header = entries + (2 * DbnPackFile.Entry02Length);
            int day16Slice1 = day16Header + DbnPackFile.Entry02Length;
            int day16Slice2 = day16Slice1 + DbnPackFile.Entry02Length;
            switch(corruption)
            {
                case "slice length":
                    fileBytes[sliceLength] = 9;
                    break;
                case "reserved bit":
                    fileBytes[day16Slice1 + 1] |= 0x80;
                    break;
                case "no header":
                    // day 16's header made slice 0 of day 16
                    BitConverter.GetBytes((ushort)16).CopyTo(fileBytes, day16Header);
                    break;
                case "header records":
                    BitConverter.GetBytes(1U).CopyTo(fileBytes, day16Header + 6);
                    break;
                case "header flag":
                    BitConverter.GetBytes((ushort)(16 | (DbnPackFile.HeaderSlice << 5) | (1 << 12))).CopyTo(fileBytes, day16Header);
                    break;
                case "slice past day":
                    BitConverter.GetBytes((ushort)(16 | (96 << 5))).CopyTo(fileBytes, day16Slice2);
                    break;
                case "slices out of order":
                    BitConverter.GetBytes((ushort)(16 | (1 << 5))).CopyTo(fileBytes, day16Slice2);
                    break;
                case "empty slice":
                    BitConverter.GetBytes(0U).CopyTo(fileBytes, day16Slice2 + 6);
                    break;
                case "day zero":
                    BitConverter.GetBytes((ushort)(DbnPackFile.HeaderSlice << 5)).CopyTo(fileBytes, entries);
                    break;
                case "block length":
                    BitConverter.GetBytes(BitConverter.ToUInt32(fileBytes, day16Slice1 + 2) + 1).CopyTo(fileBytes, day16Slice1 + 2);
                    break;
                case "zero length":
                    BitConverter.GetBytes(0U).CopyTo(fileBytes, day16Slice1 + 2);
                    break;
                case "block count":
                    BitConverter.GetBytes(1000).CopyTo(fileBytes, blockCount);
                    break;
                default:
                    // day 16's blocks made day 14's, after day 15's
                    BitConverter.GetBytes((ushort)(14 | (DbnPackFile.HeaderSlice << 5))).CopyTo(fileBytes, day16Header);
                    BitConverter.GetBytes((ushort)(14 | (1 << 5))).CopyTo(fileBytes, day16Slice1);
                    BitConverter.GetBytes((ushort)(14 | (2 << 5))).CopyTo(fileBytes, day16Slice2);
                    break;
            }

            File.WriteAllBytes(path, fileBytes);

            await Assert.ThrowsExceptionAsync<InvalidDataException>(() => DbnPackReader.OpenAsync(path, CancellationToken.None));
        }

        [TestMethod]
        public async Task WriteAsync_SymbolTooLongForTheIndex_Throws()
        {
            string symbol = new('X', ushort.MaxValue + 1);
            DbnPackDay[] days = { Slice(symbol, 16, await this.EncodeDayAsync(Call, 16, 0), Array.Empty<int>()) };

            await using(MemoryStream stream = new())
            {
                await Assert.ThrowsExceptionAsync<ArgumentException>(
                    () => DbnPackFile.WriteAsync(stream, "metadata", DbnPackOrder.BySymbolThenDay, DbnPackSliceLength.FifteenMinutes, ToAsync(days), CancellationToken.None));
            }
        }

        /// <summary>
        /// Cuts a day's DBN into a header block and slice blocks, each record into the slice given for it
        /// </summary>
        private static DbnPackDay Slice(string symbol, int day, byte[] dbn, int[] sliceOfEachRecord, int[] earlierRecordsIn = null)
        {
            int recordsOffset = DbnBlock.FindRecordsOffset(dbn);
            int recordSize = dbn.Length > recordsOffset ? dbn[recordsOffset] * 4 : 0;
            Assert.AreEqual(dbn.Length - recordsOffset, recordSize * sliceOfEachRecord.Length, "a slice for each record");
            List<DbnPackSlice> slices = sliceOfEachRecord
                .Select((slice, record) => (Slice: slice, Record: record))
                .GroupBy(record => record.Slice)
                .Select(group => new DbnPackSlice(
                    group.Key,
                    group.Count(),
                    earlierRecordsIn?.Contains(group.Key) == true,
                    DbnBlock.FromRecords(Records(dbn, group.First().Record, group.Count()), DbnPackArchive.CbboWordTransforms)))
                .ToList();
            return new DbnPackDay(symbol, day, DbnBlock.FromBytesAsTheyAre(dbn.AsSpan(0, recordsOffset)), slices);
        }

        /// <summary>
        /// Gets records of a DBN of CBBO records: those from one on, as many as asked
        /// </summary>
        private static byte[] Records(byte[] dbn, int first, int count)
        {
            int recordsOffset = DbnBlock.FindRecordsOffset(dbn);
            int recordSize = dbn[recordsOffset] * 4;
            return dbn.AsSpan(recordsOffset + (first * recordSize), count * recordSize).ToArray();
        }

        private static string[] Describe(DbnPackDay day)
        {
            return day.Slices.Select(slice => Invariant($"{slice.SliceNumber} {slice.RecordCount} {slice.HoldsEarlierRecords} {Convert.ToHexString(slice.Block.Span)}")).ToArray();
        }

        private static int CountRecords(byte[] dbn)
        {
            int recordsOffset = DbnBlock.FindRecordsOffset(dbn);
            return dbn.Length == recordsOffset ? 0 : (dbn.Length - recordsOffset) / (dbn[recordsOffset] * 4);
        }

        private static async IAsyncEnumerable<T> ToAsync<T>(IEnumerable<T> items)
        {
            foreach(T item in items)
            {
                await Task.Yield();
                yield return item;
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

        /// <summary>
        /// Writes the days as a file of either version, a <c>DBNPK02</c> file's records three to a slice
        /// </summary>
        private Task<string> WriteEitherAsync(int formatVersion, Dictionary<(string Symbol, int Day), byte[]> days, DbnPackOrder order = DbnPackOrder.ByDayThenSymbol)
        {
            return formatVersion == 1
                ? this.WriteFile01Async(days, order)
                : this.WriteFileAsync(
                    days.ToDictionary(day => day.Key, day => Slice(day.Key.Symbol, day.Key.Day, day.Value, Enumerable.Range(0, CountRecords(day.Value)).Select(r => r / 3).ToArray())),
                    order);
        }

        /// <summary>
        /// Writes days as a <c>DBNPK02</c> file of 15-minute slices, in the order's order
        /// </summary>
        private async Task<string> WriteFileAsync(Dictionary<(string Symbol, int Day), DbnPackDay> days, DbnPackOrder order = DbnPackOrder.ByDayThenSymbol, string metadata = "metadata")
        {
            DbnPackDay[] sorted = days.Values.Order(Comparer<DbnPackDay>.Create((a, b) => DbnPackOrders.Compare(order, a.Symbol, a.Day, b.Symbol, b.Day))).ToArray();
            string path = Path.Combine(this.folder, Guid.NewGuid().ToString("N") + DbnPackFile.Extension);
            await using(FileStream stream = File.Create(path))
            {
                await DbnPackFile.WriteAsync(stream, metadata, order, DbnPackSliceLength.FifteenMinutes, ToAsync(sorted), CancellationToken.None);
            }

            return path;
        }

        /// <summary>
        /// Writes days' DBN as a <c>DBNPK01</c> file, one block a day, in the order's order
        /// </summary>
        private async Task<string> WriteFile01Async(Dictionary<(string Symbol, int Day), byte[]> days, DbnPackOrder order = DbnPackOrder.ByDayThenSymbol, string metadata = "metadata")
        {
            IEnumerable<KeyValuePair<(string Symbol, int Day), byte[]>> sorted = days.Order(
                Comparer<KeyValuePair<(string Symbol, int Day), byte[]>>.Create((a, b) => DbnPackOrders.Compare(order, a.Key.Symbol, a.Key.Day, b.Key.Symbol, b.Key.Day)));
            List<DbnPack01Day> blocks = sorted.Select(day => new DbnPack01Day(day.Key.Symbol, day.Key.Day, CountRecords(day.Value), DbnBlock.FromDbn(day.Value))).ToList();
            string path = Path.Combine(this.folder, Guid.NewGuid().ToString("N") + DbnPackFile.Extension);
            await using(FileStream stream = File.Create(path))
            {
                await DbnPackFile.WriteDbnPack01Async(stream, metadata, order, ToAsync(blocks), CancellationToken.None);
            }

            return path;
        }

        /// <summary>
        /// Writes a day file of invented CBBO records as the cache does, and gets its DBN
        /// </summary>
        private async Task<byte[]> EncodeDayAsync(string symbol, int day, int recordCount)
        {
            string path = Path.Combine(this.folder, Guid.NewGuid().ToString("N") + DayFileName.Extension);
            await DayFile.WriteAsync(
                path,
                DayFileFormats.Cbbo1Min,
                CacheFixture.Opra,
                symbol,
                new DateTime(2026, 10, day, 0, 0, 0, DateTimeKind.Utc),
                CacheFixture.CreateCbboRecords(recordCount),
                overwrite: true,
                CancellationToken.None);
            return Decompress(File.ReadAllBytes(path));
        }
    }
}
