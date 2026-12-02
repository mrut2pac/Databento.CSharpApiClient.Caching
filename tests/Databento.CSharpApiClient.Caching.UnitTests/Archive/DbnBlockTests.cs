// Ignore Spelling: Cbbo

using System;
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
    /// A block of a DbnPack file decodes back to the exact DBN its day file holds, delta-encoded and shuffled when the day's records
    /// are all of one size, the day file as it is when they are not.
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
            CollectionAssert.AreEqual(dbn, DbnBlock.ToDbn(block));
        }

        [TestMethod]
        public async Task FromDbn_DayCachedAsEmpty_DecodesToItsHeader()
        {
            byte[] dbn = Decompress(await this.WriteCbboDayFileAsync(Array.Empty<CbboRecordDbn>()));

            byte[] block = DbnBlock.FromDbn(dbn);

            Assert.AreEqual((byte)DbnBlockEncoding.DeltaShuffleZstd, block[0]);
            CollectionAssert.AreEqual(dbn, DbnBlock.ToDbn(block));
        }

        [TestMethod]
        public void FromDbn_ValuesFallingAndWrapping_DecodesToItsExactDbn()
        {
            // differences that go negative, and words at both ends of the range, so a difference wraps around 2^64
            byte[] dbn = Dbn(Record(16, 100, ulong.MaxValue), Record(16, 50, 0), Record(16, ulong.MaxValue, 1), Record(16, 0, ulong.MaxValue - 1));

            byte[] block = DbnBlock.FromDbn(dbn);

            Assert.AreEqual((byte)DbnBlockEncoding.DeltaShuffleZstd, block[0]);
            CollectionAssert.AreEqual(dbn, DbnBlock.ToDbn(block));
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
            CollectionAssert.AreEqual(dbn, DbnBlock.ToDbn(block));
        }

        [TestMethod]
        public void ToDbn_BlockOfADayFile_IsItsDbn()
        {
            byte[] dbn = Dbn(Record(16, 7, 8), Record(24, 9, 10));
            byte[] block = new byte[] { (byte)DbnBlockEncoding.Zstd }.Concat(Compress(dbn)).ToArray();

            CollectionAssert.AreEqual(dbn, DbnBlock.ToDbn(block));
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
        public void ToDbn_ShuffledBlockOfNoRecordsOfOneSize_Throws()
        {
            // a shuffled block whose records do not divide by the length its first byte gives
            byte[] arranged = Dbn(Record(16, 1, 2)).Concat(new byte[] { 0 }).ToArray();
            byte[] block = new byte[] { (byte)DbnBlockEncoding.DeltaShuffleZstd }.Concat(Compress(arranged)).ToArray();

            Assert.ThrowsException<InvalidDataException>(() => DbnBlock.ToDbn(block));
        }

        [TestMethod]
        public void ToDbn_EncodingUnknown_Throws()
        {
            byte[] block = DbnBlock.FromDbn(Dbn(Record(16, 1, 2)));
            block[0] = 9;

            Assert.ThrowsException<InvalidDataException>(() => DbnBlock.ToDbn(block));
        }

        [TestMethod]
        public void ToDbn_BodyNoZstd_Throws()
        {
            Assert.ThrowsException<InvalidDataException>(() => DbnBlock.ToDbn(new byte[] { (byte)DbnBlockEncoding.DeltaShuffleZstd, 1, 2, 3, 4 }));
            Assert.ThrowsException<InvalidDataException>(() => DbnBlock.ToDbn(Array.Empty<byte>()));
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
                    CollectionAssert.AreEqual(dbn, DbnBlock.ToDbn(block), what);
                }
            }
        }

        [TestMethod]
        [DataRow(0)]
        [DataRow(7)]
        [DataRow(9)]
        [DataRow(1003)]
        public void ToDbn_BlockAs1Point9WroteIt_DecodesToItsExactDbn(int count)
        {
            foreach(Pattern pattern in Enum.GetValues<Pattern>())
            {
                byte[] dbn = Dbn(Records(80, count, pattern));
                byte[] block = new byte[] { (byte)DbnBlockEncoding.DeltaShuffleZstd }.Concat(Compress(ArrangeByteAtATime(dbn, 80, count))).ToArray();

                CollectionAssert.AreEqual(dbn, DbnBlock.ToDbn(block), Invariant($"{count} records, {pattern}"));
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void ToDbn_FrameThatStatesNoSize_DecodesAsAStream(bool shuffled)
        {
            DbnBlockEncoding encoding = shuffled ? DbnBlockEncoding.DeltaShuffleZstd : DbnBlockEncoding.Zstd;
            byte[] dbn = Dbn(Records(16, 21, Pattern.Random));
            byte[] body = shuffled ? ArrangeByteAtATime(dbn, 16, 21) : dbn;
            byte[] frame = CompressAsStream(body);
            Assert.AreEqual(0, frame[4] & 0xE0, "the frame's header states no content size, nor that it is a single segment");

            byte[] block = new byte[] { (byte)encoding }.Concat(frame).ToArray();

            CollectionAssert.AreEqual(dbn, DbnBlock.ToDbn(block));
        }

        [TestMethod]
        public void ToDbn_FrameCutShort_Throws()
        {
            byte[] block = DbnBlock.FromDbn(Dbn(Records(16, 200, Pattern.Random)));

            Assert.ThrowsException<InvalidDataException>(() => DbnBlock.ToDbn(block.AsSpan(0, block.Length - 5)));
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
        /// Arranges a DBN's records a byte at a time, as 1.9.0 wrote its shuffled blocks: the header as it is, then byte b of record r's
        /// difference from record r - 1 at plane b, position r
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
            await DayFile.WriteAsync(path, DayFileFormats.Cbbo1Min, CacheFixture.Opra, "SPXW  261016C06600000", new DateTime(2026, 10, 16, 0, 0, 0, DateTimeKind.Utc), records, overwrite: true, CancellationToken.None);
            return File.ReadAllBytes(path);
        }
    }
}
