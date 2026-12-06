// Ignore Spelling: Cbbo

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive.DbnPack;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.DataModel.Dbn;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZstdSharp;

namespace Databento.CSharpApiClient.Caching.UnitTests.Archive
{
    /// <summary>
    /// A block of a DbnPack file decodes back to the exact DBN its day file holds, delta-encoded and shuffled when the day's records are all of one size, the day file as it is when they are not.
    /// </summary>
    [TestClass]
    public sealed class DbnBlockTests
    {
        private string folder;

        [TestInitialize]
        public void Initialize()
        {
            this.folder = Path.Combine(Path.GetTempPath(), "dbnblock-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(this.folder);
        }

        [TestCleanup]
        public void Cleanup()
        {
            Directory.Delete(this.folder, recursive: true);
        }

        [TestMethod]
        [DataRow(1)]
        [DataRow(390)]
        public async Task FromDbn_CbboDay_ShufflesAndDecodesToItsExactDbn(int records)
        {
            byte[] dbn = Decompress(await this.WriteCbboDayFileAsync(CacheFixture.CreateCbboRecords(records)));

            byte[] block = DbnBlock.FromDbn(dbn);

            Assert.AreEqual((byte)DbnBlockEncoding.DeltaShuffleZstd, block[0]);
            CollectionAssert.AreEqual(dbn, DbnBlock.Decode(block));
        }

        [TestMethod]
        public async Task DecodeAfter_EveryEncoding_PutsThePrefixBeforeTheBytesDecodeReturns()
        {
            byte[] prefix = { 1, 2, 3 };
            byte[] recordBytes = Records(80, 1170, Pattern.Rising).SelectMany(record => record).ToArray();
            byte[][] blocks =
            {
                DbnBlock.FromBytesAsTheyAre(Record(80, 7, 8)),
                DbnBlock.FromDbn(Decompress(await this.WriteCbboDayFileAsync(CacheFixture.CreateCbboRecords(390)))),
                DbnBlock.EncodeWordTransformed(recordBytes, Caching.Archive.DbnPackArchive.CbboWordTransforms),
            };

            foreach(byte[] block in blocks)
            {
                byte[] buffer = DbnBlock.DecodeAfter(block, prefix, out int length, out bool rented);

                Assert.IsTrue(rented, Invariant($"encoding {block[0]}"));
                CollectionAssert.AreEqual(prefix.Concat(DbnBlock.Decode(block)).ToArray(), buffer.AsSpan(0, length).ToArray(), Invariant($"encoding {block[0]}"));
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        [TestMethod]
        public void DecodeAfter_DayOfABboMinuteSchema_TakesNoLargeObject()
        {
            // a bbo-1m day: 1,170 records of 80 bytes, 93,600 bytes, over the 85,000 that go on the large-object heap
            byte[] recordBytes = Records(80, 1170, Pattern.Rising).SelectMany(record => record).ToArray();
            byte[] block = DbnBlock.EncodeWordTransformed(recordBytes, Caching.Archive.DbnPackArchive.CbboWordTransforms);
            byte[] prefix = new byte[100];
            ArrayPool<byte>.Shared.Return(DbnBlock.DecodeAfter(block, prefix, out _, out _));

            long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            byte[] buffer = DbnBlock.DecodeAfter(block, prefix, out _, out _);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
            ArrayPool<byte>.Shared.Return(buffer);

            Assert.IsTrue(allocated < 85_000, Invariant($"{allocated} bytes allocated"));
        }

        [TestMethod]
        public async Task FromDbn_DayCachedAsEmpty_DecodesToItsHeader()
        {
            byte[] dbn = Decompress(await this.WriteCbboDayFileAsync(Array.Empty<CbboRecordDbn>()));

            byte[] block = DbnBlock.FromDbn(dbn);

            Assert.AreEqual((byte)DbnBlockEncoding.DeltaShuffleZstd, block[0]);
            CollectionAssert.AreEqual(dbn, DbnBlock.Decode(block));
        }

        [TestMethod]
        public void FromDbn_ValuesFallingAndWrapping_DecodesToItsExactDbn()
        {
            // differences that go negative, and words at both ends of the range, so a difference wraps around 2^64
            byte[] dbn = Dbn(Record(16, 100, ulong.MaxValue), Record(16, 50, 0), Record(16, ulong.MaxValue, 1), Record(16, 0, ulong.MaxValue - 1));

            byte[] block = DbnBlock.FromDbn(dbn);

            Assert.AreEqual((byte)DbnBlockEncoding.DeltaShuffleZstd, block[0]);
            CollectionAssert.AreEqual(dbn, DbnBlock.Decode(block));
        }

        [TestMethod]
        [DataRow(16, 24)]
        [DataRow(20, 20)]
        public void FromDbn_RecordsNotOneSizeOfWords_CompressesItAsItIs(int firstSize, int secondSize)
        {
            byte[] dbn = Dbn(Record(firstSize, 7, 8), Record(secondSize, 9, 10));

            byte[] block = DbnBlock.FromDbn(dbn);

            Assert.AreEqual((byte)DbnBlockEncoding.Zstd, block[0]);
            CollectionAssert.AreEqual(dbn, Decompress(block.Skip(1).ToArray()), "a zstd-compressed DBN, as a day file holds it");
            CollectionAssert.AreEqual(dbn, DbnBlock.Decode(block));
        }

        [TestMethod]
        public void Decode_BlockOfADayFile_IsItsDbn()
        {
            byte[] dbn = Dbn(Record(16, 7, 8), Record(24, 9, 10));
            byte[] block = new byte[] { (byte)DbnBlockEncoding.Zstd }.Concat(Compress(dbn)).ToArray();

            CollectionAssert.AreEqual(dbn, DbnBlock.Decode(block));
        }

        [TestMethod]
        [DataRow(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 }, DisplayName = "no DBN")]
        [DataRow(new byte[] { (byte)'D', (byte)'B', (byte)'N', 2, 255, 0, 0, 0, 1 }, DisplayName = "more metadata than bytes")]
        [DataRow(new byte[] { (byte)'D', (byte)'B' }, DisplayName = "too short")]
        public void FromDbn_NoDbn_Throws(byte[] bytes)
        {
            Assert.ThrowsException<InvalidDataException>(() => DbnBlock.FromDbn(bytes));
        }

        [TestMethod]
        public void Decode_ShuffledBlockOfNoRecordsOfOneSize_Throws()
        {
            // a shuffled block whose records do not divide by the length its first byte gives
            byte[] arranged = Dbn(Record(16, 1, 2)).Concat(new byte[] { 0 }).ToArray();
            byte[] block = new byte[] { (byte)DbnBlockEncoding.DeltaShuffleZstd }.Concat(Compress(arranged)).ToArray();

            Assert.ThrowsException<InvalidDataException>(() => DbnBlock.Decode(block));
        }

        [TestMethod]
        public void Decode_EncodingUnknown_Throws()
        {
            byte[] block = DbnBlock.FromDbn(Dbn(Record(16, 1, 2)));
            block[0] = 9;

            Assert.ThrowsException<InvalidDataException>(() => DbnBlock.Decode(block));
        }

        [TestMethod]
        public void Decode_BodyNoZstd_Throws()
        {
            Assert.ThrowsException<InvalidDataException>(() => DbnBlock.Decode(new byte[] { (byte)DbnBlockEncoding.DeltaShuffleZstd, 1, 2, 3, 4 }));
            Assert.ThrowsException<InvalidDataException>(() => DbnBlock.Decode(Array.Empty<byte>()));
        }

        [TestMethod]
        [DataRow(0)]
        [DataRow(1)]
        [DataRow(7)]
        [DataRow(8)]
        [DataRow(9)]
        [DataRow(15)]
        [DataRow(16)]
        [DataRow(1003)]
        public void FromDbn_RecordCounts_ArrangeAsTheByteAtATimeCodecAndDecodeExactly(int count)
        {
            foreach(int size in new[] { 8, 16, 80, 1016 })
            {
                foreach(Pattern pattern in Enum.GetValues<Pattern>())
                {
                    byte[] dbn = Dbn(Records(size, count, pattern));

                    byte[] block = DbnBlock.FromDbn(dbn);

                    string what = Invariant($"{count} records of {size} bytes, {pattern}");
                    Assert.AreEqual((byte)DbnBlockEncoding.DeltaShuffleZstd, block[0], what);
                    CollectionAssert.AreEqual(ArrangeByteAtATime(dbn, size, count), Decompress(block.Skip(1).ToArray()), what + ": the arrangement 1.9.0 wrote");
                    CollectionAssert.AreEqual(dbn, DbnBlock.Decode(block), what);
                }
            }
        }

        [TestMethod]
        [DataRow(0)]
        [DataRow(7)]
        [DataRow(9)]
        [DataRow(1003)]
        public void Decode_BlockAs1Point9WroteIt_DecodesToItsExactDbn(int count)
        {
            foreach(Pattern pattern in Enum.GetValues<Pattern>())
            {
                byte[] dbn = Dbn(Records(80, count, pattern));
                byte[] block = new byte[] { (byte)DbnBlockEncoding.DeltaShuffleZstd }.Concat(Compress(ArrangeByteAtATime(dbn, 80, count))).ToArray();

                CollectionAssert.AreEqual(dbn, DbnBlock.Decode(block), Invariant($"{count} records, {pattern}"));
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void Decode_FrameThatStatesNoSize_DecodesAsAStream(bool shuffled)
        {
            DbnBlockEncoding encoding = shuffled ? DbnBlockEncoding.DeltaShuffleZstd : DbnBlockEncoding.Zstd;
            byte[] dbn = Dbn(Records(16, 21, Pattern.Random));
            byte[] body = shuffled ? ArrangeByteAtATime(dbn, 16, 21) : dbn;
            byte[] frame = CompressAsStream(body);
            Assert.AreEqual(0, frame[4] & 0xE0, "the frame's header states no content size, nor that it is a single segment");

            byte[] block = new byte[] { (byte)encoding }.Concat(frame).ToArray();

            CollectionAssert.AreEqual(dbn, DbnBlock.Decode(block));
            byte[] buffer = DbnBlock.DecodeAfter(block, new byte[] { 1, 2, 3 }, out int length, out bool rented);
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }.Concat(dbn).ToArray(), buffer.AsSpan(0, length).ToArray());
            if(rented)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        [TestMethod]
        public void Decode_FrameCutShort_Throws()
        {
            byte[] block = DbnBlock.FromDbn(Dbn(Records(16, 200, Pattern.Random)));

            Assert.ThrowsException<InvalidDataException>(() => DbnBlock.Decode(block.AsSpan(0, block.Length - 5)));
        }

        [TestMethod]
        [DataRow(16, 3, 48, 40, DisplayName = "planes shorter than the records")]
        [DataRow(16, 3, 40, 40, DisplayName = "records shorter than the count")]
        [DataRow(12, 2, 24, 24, DisplayName = "a size not of 8-byte words")]
        public void DeltaEncodeAndShuffleAndBack_LayoutThatDoesNotFit_Throws(int size, int count, int fromLength, int toLength)
        {
            Assert.ThrowsException<ArgumentException>(() => DbnBlock.DeltaEncodeAndShuffle(new byte[fromLength], new byte[toLength], size, count));
            Assert.ThrowsException<ArgumentException>(() => DbnBlock.UnshuffleAndDeltaDecode(new byte[fromLength], new byte[toLength], size, count));
        }

        [TestMethod]
        public void Transpose_EightWords_SwapsRowsAndColumns()
        {
            ulong[] rows = new ulong[8];
            for(int k = 0; k < 8; ++k)
            {
                for(int i = 0; i < 8; ++i)
                {
                    rows[k] |= (ulong)((k * 16) + i) << (8 * i);
                }
            }

            DbnBlock.Transpose(ref rows[0], ref rows[1], ref rows[2], ref rows[3], ref rows[4], ref rows[5], ref rows[6], ref rows[7]);

            for(int k = 0; k < 8; ++k)
            {
                for(int i = 0; i < 8; ++i)
                {
                    Assert.AreEqual((i * 16) + k, (int)((rows[k] >> (8 * i)) & 0xFF), Invariant($"byte {i} of word {k}"));
                }
            }
        }

        [TestMethod]
        [DataRow(0)]
        [DataRow(1)]
        [DataRow(7)]
        [DataRow(8)]
        [DataRow(9)]
        [DataRow(16)]
        [DataRow(1003)]
        public void FromRecords_EveryTransformAndPattern_DecodesToTheExactRecords(int count)
        {
            foreach(int size in new[] { 8, 16, 80, 1016 })
            {
                foreach(Pattern pattern in Enum.GetValues<Pattern>())
                {
                    byte[] recordBytes = Records(size, count, pattern).SelectMany(record => record).ToArray();
                    foreach(DbnWordTransform[] transforms in TransformTables(size / 8))
                    {
                        string what = Invariant($"{count} records of {size} bytes, {pattern}, {string.Join(",", transforms)}");
                        byte[] block = DbnBlock.FromRecords(recordBytes, transforms);
                        CollectionAssert.AreEqual(recordBytes, DbnBlock.Decode(block), what);
                        if(count > 0)
                        {
                            byte[] transformedBlock = DbnBlock.EncodeWordTransformed(recordBytes, transforms);
                            Assert.AreEqual((byte)DbnBlockEncoding.WordTransformShuffleZstd, transformedBlock[0], what);
                            CollectionAssert.AreEqual(recordBytes, DbnBlock.Decode(transformedBlock), what);
                        }
                    }
                }
            }
        }

        [TestMethod]
        public void FromRecords_CbboTable_WritesTheRecordSizeThenEachWordsTransform()
        {
            byte[] recordBytes = Records(80, 20, Pattern.Random).SelectMany(record => record).ToArray();

            byte[] block = DbnBlock.EncodeWordTransformed(recordBytes, Caching.Archive.DbnPackArchive.CbboWordTransforms);

            Assert.AreEqual((byte)DbnBlockEncoding.WordTransformShuffleZstd, block[0]);
            Assert.AreEqual(20, block[1], "the record size in 4-byte units, as DBN keeps it");

            // 2 bits a word, word 0 in the low bits: none, delta, zigzag, none | delta, none, zigzag, zigzag | none, none
            CollectionAssert.AreEqual(new byte[] { 0b00_10_01_00, 0b10_10_00_01, 0b0000_00_00 }, block[2..5]);
            CollectionAssert.AreEqual(recordBytes, DbnBlock.Decode(block));
        }

        [TestMethod]
        [DataRow(16)]
        [DataRow(80)]
        public void FromRecords_NoTableForTheSize_ZigzagsEveryWord(int size)
        {
            byte[] recordBytes = Records(size, 3, Pattern.Falling).SelectMany(record => record).ToArray();

            byte[] block = DbnBlock.EncodeWordTransformed(recordBytes, size == 80 ? Array.Empty<DbnWordTransform>() : Caching.Archive.DbnPackArchive.CbboWordTransforms);

            int wordCount = size / 8;
            for(int w = 0; w < wordCount; ++w)
            {
                Assert.AreEqual((int)DbnWordTransform.ZigzagDelta, (block[2 + (w / 4)] >> (2 * (w % 4))) & 3, Invariant($"word {w}"));
            }

            CollectionAssert.AreEqual(recordBytes, DbnBlock.Decode(block));
        }

        [TestMethod]
        [DataRow(1, (byte)DbnBlockEncoding.Zstd, DisplayName = "one record: plain zstd, as no shuffle pays for its head")]
        [DataRow(400, (byte)DbnBlockEncoding.WordTransformShuffleZstd, DisplayName = "a day of rising records: encoding 2")]
        public void FromRecords_Smallest_KeepsTheSmallerBlock(int count, byte expectedEncoding)
        {
            byte[] recordBytes = Records(80, count, Pattern.Rising).SelectMany(record => record).ToArray();
            byte[] plainBlock = DbnBlock.FromBytesAsTheyAre(recordBytes);
            byte[] transformedBlock = DbnBlock.EncodeWordTransformed(recordBytes, Caching.Archive.DbnPackArchive.CbboWordTransforms);

            byte[] block = DbnBlock.FromRecords(recordBytes, Caching.Archive.DbnPackArchive.CbboWordTransforms, DbnBlock.CompressionLevel, DbnBlockEncodingChoice.Smallest);

            Assert.AreEqual(expectedEncoding, block[0]);
            Assert.AreEqual(Math.Min(plainBlock.Length, transformedBlock.Length), block.Length);
            CollectionAssert.AreEqual(recordBytes, DbnBlock.Decode(block));
        }

        [TestMethod]
        public void FromRecords_ZstdOnly_WritesPlainZstdWhereEncoding2IsSmaller()
        {
            byte[] recordBytes = Records(80, 400, Pattern.Rising).SelectMany(record => record).ToArray();
            byte[] plainBlock = DbnBlock.FromBytesAsTheyAre(recordBytes);
            Assert.IsTrue(DbnBlock.EncodeWordTransformed(recordBytes, Caching.Archive.DbnPackArchive.CbboWordTransforms).Length < plainBlock.Length, "encoding 2 is the smaller here");

            byte[] block = DbnBlock.FromRecords(recordBytes, Caching.Archive.DbnPackArchive.CbboWordTransforms, DbnBlock.CompressionLevel, DbnBlockEncodingChoice.ZstdOnly);

            Assert.AreEqual((byte)DbnBlockEncoding.Zstd, block[0]);
            CollectionAssert.AreEqual(plainBlock, block);
            CollectionAssert.AreEqual(recordBytes, DbnBlock.Decode(block));
        }

        [TestMethod]
        public void FromRecords_WordTransformShuffleZstdTheDefault_WritesEncoding2WherePlainZstdIsSmaller()
        {
            byte[] recordBytes = Records(80, 1, Pattern.Rising).SelectMany(record => record).ToArray();
            byte[] transformedBlock = DbnBlock.EncodeWordTransformed(recordBytes, Caching.Archive.DbnPackArchive.CbboWordTransforms);
            Assert.IsTrue(DbnBlock.FromBytesAsTheyAre(recordBytes).Length < transformedBlock.Length, "plain zstd is the smaller here");

            byte[] block = DbnBlock.FromRecords(recordBytes, Caching.Archive.DbnPackArchive.CbboWordTransforms, DbnBlock.CompressionLevel, DbnBlockEncodingChoice.WordTransformShuffleZstd);

            Assert.AreEqual((byte)DbnBlockEncoding.WordTransformShuffleZstd, block[0]);
            CollectionAssert.AreEqual(transformedBlock, block);
            CollectionAssert.AreEqual(block, DbnBlock.FromRecords(recordBytes, Caching.Archive.DbnPackArchive.CbboWordTransforms), "the default");
            CollectionAssert.AreEqual(recordBytes, DbnBlock.Decode(block));
        }

        [TestMethod]
        public void FromRecords_WordTransformShuffleZstdOnRecordsNotOneSizeOfWords_CompressesThemAsTheyAre()
        {
            byte[] recordBytes = Record(16, 7, 8).Concat(Record(24, 9, 10)).ToArray();

            byte[] block = DbnBlock.FromRecords(recordBytes, Caching.Archive.DbnPackArchive.CbboWordTransforms, DbnBlock.CompressionLevel, DbnBlockEncodingChoice.WordTransformShuffleZstd);

            Assert.AreEqual((byte)DbnBlockEncoding.Zstd, block[0]);
            CollectionAssert.AreEqual(recordBytes, DbnBlock.Decode(block));
        }

        [TestMethod]
        [DataRow(DbnBlockEncodingChoice.Smallest)]
        [DataRow(DbnBlockEncodingChoice.ZstdOnly)]
        [DataRow(DbnBlockEncodingChoice.WordTransformShuffleZstd)]
        public void FromRecords_AnyChoice_DecodesToTheExactRecords(DbnBlockEncodingChoice choice)
        {
            byte[] recordBytes = Records(80, 2000, Pattern.Extreme).SelectMany(record => record).ToArray();

            byte[] block = DbnBlock.FromRecords(recordBytes, Caching.Archive.DbnPackArchive.CbboWordTransforms, DbnBlock.CompressionLevel, choice);

            CollectionAssert.AreEqual(recordBytes, DbnBlock.Decode(block));
        }

        [TestMethod]
        public void FromRecords_NoSuchChoice_Throws()
        {
            byte[] recordBytes = Records(80, 4, Pattern.Rising).SelectMany(record => record).ToArray();

            Assert.ThrowsException<ArgumentOutOfRangeException>(
                () => DbnBlock.FromRecords(recordBytes, Caching.Archive.DbnPackArchive.CbboWordTransforms, DbnBlock.CompressionLevel, (DbnBlockEncodingChoice)99));
        }

        [TestMethod]
        public void EncodeWordTransformed_RecordsNotOneSizeOfWords_Throws()
        {
            Assert.ThrowsException<ArgumentException>(() => DbnBlock.EncodeWordTransformed(Record(16, 7, 8).Concat(Record(24, 9, 10)).ToArray(), Array.Empty<DbnWordTransform>()));
            Assert.ThrowsException<ArgumentException>(() => DbnBlock.EncodeWordTransformed(Array.Empty<byte>(), Array.Empty<DbnWordTransform>()));
        }

        [TestMethod]
        [DataRow(16, 24)]
        [DataRow(20, 20)]
        public void FromRecords_RecordsNotOneSizeOfWords_CompressesThemAsTheyAre(int firstSize, int secondSize)
        {
            byte[] recordBytes = Record(firstSize, 7, 8).Concat(Record(secondSize, 9, 10)).ToArray();

            byte[] block = DbnBlock.FromRecords(recordBytes, Caching.Archive.DbnPackArchive.CbboWordTransforms);

            Assert.AreEqual((byte)DbnBlockEncoding.Zstd, block[0]);
            CollectionAssert.AreEqual(recordBytes, DbnBlock.Decode(block));
        }

        [TestMethod]
        [DataRow(DbnBlock.MinCompressionLevel)]
        [DataRow(DbnBlock.CompressionLevel)]
        [DataRow(9)]
        [DataRow(DbnBlock.MaxCompressionLevel)]
        public void FromRecords_AnyLevel_DecodesToTheExactRecords(int level)
        {
            byte[] recordBytes = Records(80, 2000, Pattern.Extreme).SelectMany(record => record).ToArray();

            byte[] block = DbnBlock.FromRecords(recordBytes, Caching.Archive.DbnPackArchive.CbboWordTransforms, level);

            CollectionAssert.AreEqual(recordBytes, DbnBlock.Decode(block));
        }

        [TestMethod]
        public void FromRecords_HigherLevel_WritesASmallerBlock()
        {
            byte[] recordBytes = Records(80, 2000, Pattern.Extreme).SelectMany(record => record).ToArray();

            byte[] fastest = DbnBlock.FromRecords(recordBytes, Caching.Archive.DbnPackArchive.CbboWordTransforms, DbnBlock.MinCompressionLevel);
            byte[] smallest = DbnBlock.FromRecords(recordBytes, Caching.Archive.DbnPackArchive.CbboWordTransforms, 19);

            Assert.IsTrue(smallest.Length < fastest.Length, Invariant($"level 19 wrote {smallest.Length} bytes, level 1 {fastest.Length}"));
        }

        [TestMethod]
        [DataRow(DbnBlock.MinCompressionLevel - 1)]
        [DataRow(DbnBlock.MaxCompressionLevel + 1)]
        public void FromRecordsAndFromBytesAsTheyAre_LevelOutOfRange_Throw(int level)
        {
            byte[] recordBytes = Records(80, 4, Pattern.Rising).SelectMany(record => record).ToArray();

            Assert.ThrowsException<ArgumentOutOfRangeException>(() => DbnBlock.FromRecords(recordBytes, Caching.Archive.DbnPackArchive.CbboWordTransforms, level));
            Assert.ThrowsException<ArgumentOutOfRangeException>(() => DbnBlock.FromBytesAsTheyAre(recordBytes, level));
        }

        [TestMethod]
        public void FromRecords_RecordRunningPastTheBytes_Throws()
        {
            byte[] recordBytes = Record(16, 1, 2).Concat(Record(16, 3, 4)[..8]).ToArray();

            Assert.ThrowsException<InvalidDataException>(() => DbnBlock.FromRecords(recordBytes, Array.Empty<DbnWordTransform>()));
            Assert.ThrowsException<InvalidDataException>(
                () => DbnBlock.FromRecords(recordBytes, Array.Empty<DbnWordTransform>(), DbnBlock.CompressionLevel, DbnBlockEncodingChoice.ZstdOnly));
        }

        [TestMethod]
        public void TransformAndShuffle_FallingPriceZigzagged_LeavesTheHighPlanesZero()
        {
            // one word a record, falling 250,000 a record: a zigzagged fall is small and positive, a plain delta's fills the high bytes with 0xFF
            byte[][] records = Enumerable.Range(0, 16).Select(r => BitConverter.GetBytes(9_000_000_000UL - ((ulong)r * 250_000UL))).ToArray();
            byte[] recordBytes = records.SelectMany(record => record).ToArray();
            byte[] zigzagPlanes = new byte[recordBytes.Length];
            byte[] deltaPlanes = new byte[recordBytes.Length];

            DbnBlock.TransformAndShuffle(recordBytes, zigzagPlanes, 8, 16, new[] { DbnWordTransform.ZigzagDelta });
            DbnBlock.TransformAndShuffle(recordBytes, deltaPlanes, 8, 16, new[] { DbnWordTransform.Delta });

            for(int plane = 3; plane < 8; ++plane)
            {
                Assert.IsTrue(zigzagPlanes.Skip((plane * 16) + 1).Take(15).All(value => value == 0), Invariant($"zigzag plane {plane}"));
            }

            Assert.IsTrue(deltaPlanes.Skip((7 * 16) + 1).Take(15).All(value => value == 0xFF), "a plain delta's top plane");
        }

        [TestMethod]
        [DataRow(0UL, 0UL)]
        [DataRow(ulong.MaxValue, 1UL, DisplayName = "-1")]
        [DataRow(1UL, 2UL)]
        [DataRow(ulong.MaxValue - 1, 3UL, DisplayName = "-2")]
        [DataRow(1UL << 63, ulong.MaxValue, DisplayName = "the most negative")]
        [DataRow((ulong)long.MaxValue, ulong.MaxValue - 1, DisplayName = "the most positive")]
        public void Zigzag_SignedDifference_InterleavesAndUndoes(ulong difference, ulong zigzagged)
        {
            Assert.AreEqual(zigzagged, DbnBlock.Zigzag(difference));
            Assert.AreEqual(difference, DbnBlock.Unzigzag(zigzagged));
        }

        [TestMethod]
        [DataRow(new byte[] { 2 }, DisplayName = "no record size")]
        [DataRow(new byte[] { 2, 0 }, DisplayName = "records of no size")]
        [DataRow(new byte[] { 2, 5, 0 }, DisplayName = "records of 20 bytes")]
        [DataRow(new byte[] { 2, 20, 0, 0 }, DisplayName = "the transforms cut short")]
        public void Decode_Encoding2HeadCorrupt_Throws(byte[] block)
        {
            Assert.ThrowsException<InvalidDataException>(() => DbnBlock.Decode(block));
        }

        [TestMethod]
        [DataRow(2, 0b11, DisplayName = "transform 3")]
        [DataRow(4, 0b01_00_00_00, DisplayName = "a transform for a word past the record's")]
        public void Decode_Encoding2TransformOfNoWord_Throws(int at, int value)
        {
            byte[] block = DbnBlock.EncodeWordTransformed(Records(80, 9, Pattern.Random).SelectMany(record => record).ToArray(), Caching.Archive.DbnPackArchive.CbboWordTransforms);
            block[at] |= (byte)value;

            Assert.ThrowsException<InvalidDataException>(() => DbnBlock.Decode(block));
        }

        [TestMethod]
        public void Decode_Encoding2OfNoWholeRecords_Throws()
        {
            byte[] block = new byte[] { (byte)DbnBlockEncoding.WordTransformShuffleZstd, 4, 0 }.Concat(Compress(new byte[24])).ToArray();

            Assert.ThrowsException<InvalidDataException>(() => DbnBlock.Decode(block), "24 bytes are no whole number of 16-byte records");
        }

        /// <summary>
        /// Gets tables of transforms for a record of so many words: each transform on every word, and the three in turn
        /// </summary>
        private static DbnWordTransform[][] TransformTables(int wordCount)
        {
            return Enum.GetValues<DbnWordTransform>()
                .Select(transform => Enumerable.Repeat(transform, wordCount).ToArray())
                .Append(Enumerable.Range(0, wordCount).Select(w => (DbnWordTransform)(w % 3)).ToArray())
                .ToArray();
        }

        /// <summary>
        /// How the 8-byte words after a record's first change from one record to the next
        /// </summary>
        public enum Pattern
        {
            Rising,
            Falling,
            Flat,
            Extreme,
            Random,
        }

        /// <summary>
        /// Builds records of a size whose first byte is their length in 4-byte units and whose other words follow a pattern
        /// </summary>
        private static byte[][] Records(int size, int count, Pattern pattern)
        {
            Random random = new(20261202 + count + size);
            byte[][] records = new byte[count][];
            for(int r = 0; r < count; ++r)
            {
                byte[] record = new byte[size];
                for(int w = 0; w < size / 8; ++w)
                {
                    ulong value = pattern switch
                    {
                        Pattern.Rising => 1_700_000_000_000_000_000UL + ((ulong)r * 1_000_000_000UL) + (ulong)w,
                        Pattern.Falling => 9_000_000_000UL - ((ulong)r * 250_000UL) - (ulong)w,
                        Pattern.Flat => 0x0123_4567_89AB_CDEFUL + (ulong)w,
                        Pattern.Extreme => ((r + w) % 3) switch
                        {
                            0 => ulong.MaxValue,
                            1 => 0,
                            _ => 1UL << 63,
                        },
                        _ => (ulong)random.NextInt64() ^ ((ulong)random.Next() << 40),
                    };
                    BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(w * 8), value);
                }

                // the first byte is the record's length, as DBN has it, whatever the pattern put there
                record[0] = (byte)(size / 4);
                records[r] = record;
            }

            return records;
        }

        /// <summary>
        /// Arranges a DBN's records a byte at a time, as 1.9.0 wrote its shuffled blocks: the header as it is, then byte b of record r's difference from record r - 1 at plane b, position r
        /// </summary>
        private static byte[] ArrangeByteAtATime(byte[] dbn, int size, int count)
        {
            int start = dbn.Length - (size * count);
            byte[] arranged = new byte[dbn.Length];
            dbn.AsSpan(0, start).CopyTo(arranged);
            byte[] difference = new byte[size];
            for(int r = 0; r < count; ++r)
            {
                for(int w = 0; w < size; w += 8)
                {
                    ulong current = BinaryPrimitives.ReadUInt64LittleEndian(dbn.AsSpan(start + (r * size) + w));
                    ulong previous = r == 0 ? 0 : BinaryPrimitives.ReadUInt64LittleEndian(dbn.AsSpan(start + ((r - 1) * size) + w));
                    BinaryPrimitives.WriteUInt64LittleEndian(difference.AsSpan(w), current - previous);
                }

                for(int b = 0; b < size; ++b)
                {
                    arranged[start + (b * count) + r] = difference[b];
                }
            }

            return arranged;
        }

        private static byte[] CompressAsStream(byte[] bytes)
        {
            using MemoryStream target = new();
            using(CompressionStream zstd = new(target, DbnBlock.CompressionLevel, leaveOpen: true))
            {
                zstd.Write(bytes);
            }

            return target.ToArray();
        }

        /// <summary>
        /// Builds a DBN of records: "DBN", version 2, 4 bytes of metadata, then the records
        /// </summary>
        private static byte[] Dbn(params byte[][] records)
        {
            byte[] prelude = { (byte)'D', (byte)'B', (byte)'N', 2, 4, 0, 0, 0, 0xAA, 0xBB, 0xCC, 0xDD };
            return prelude.Concat(records.SelectMany(record => record)).ToArray();
        }

        /// <summary>
        /// Builds a record of a size whose first byte is its length in 4-byte units, its 8-byte words after the first two values given
        /// </summary>
        private static byte[] Record(int size, ulong first, ulong second)
        {
            byte[] record = new byte[size];
            record[0] = (byte)(size / 4);
            record[1] = 0xC1;
            if(size >= 16)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(8), first);
            }

            if(size >= 24)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(16), second);
            }
            else if(size >= 16)
            {
                // the second value goes into the first word's spare bytes, so it still changes from record to record
                record[2] = (byte)second;
            }

            return record;
        }

        private static byte[] Compress(byte[] bytes)
        {
            using Compressor compressor = new(DbnBlock.CompressionLevel);
            return compressor.Wrap(bytes).ToArray();
        }

        private static byte[] Decompress(byte[] compressed)
        {
            using MemoryStream source = new(compressed, writable: false);
            using DecompressionStream zstd = new(source);
            using MemoryStream target = new();
            zstd.CopyTo(target);
            return target.ToArray();
        }

        private async Task<byte[]> WriteCbboDayFileAsync(CbboRecordDbn[] records)
        {
            string path = Path.Combine(this.folder, Guid.NewGuid().ToString("N") + DayFileName.Extension);
            await DayFile.WriteAsync(
                path,
                DayFileFormats.Cbbo1Min,
                CacheFixture.Opra,
                "SPXW  261016C06600000",
                new DateTime(2026, 10, 16, 0, 0, 0, DateTimeKind.Utc),
                records,
                overwrite: true,
                CancellationToken.None);
            return File.ReadAllBytes(path);
        }
    }
}
