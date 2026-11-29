// Ignore Spelling: Cbbo

using System;
using System.Buffers.Binary;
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
    /// A block of a DBN blocks archive file decodes back to the exact DBN its day file holds, shuffled and delta-encoded when the day's records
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

            Assert.AreEqual((byte)DbnBlockEncoding.ShuffleDeltaZstd, block[0]);
            CollectionAssert.AreEqual(dbn, DbnBlock.ToDbn(block));
        }

        [TestMethod]
        public async Task FromDbn_DayCachedAsEmpty_DecodesToItsHeader()
        {
            byte[] dbn = Decompress(await this.WriteCbboDayFileAsync(Array.Empty<CbboRecordDbn>()));

            byte[] block = DbnBlock.FromDbn(dbn);

            Assert.AreEqual((byte)DbnBlockEncoding.ShuffleDeltaZstd, block[0]);
            CollectionAssert.AreEqual(dbn, DbnBlock.ToDbn(block));
        }

        [TestMethod]
        public void FromDbn_ValuesFallingAndWrapping_DecodesToItsExactDbn()
        {
            // differences that go negative, and words at both ends of the range, so a difference wraps around 2^64
            byte[] dbn = Dbn(Record(16, 100, ulong.MaxValue), Record(16, 50, 0), Record(16, ulong.MaxValue, 1), Record(16, 0, ulong.MaxValue - 1));

            byte[] block = DbnBlock.FromDbn(dbn);

            Assert.AreEqual((byte)DbnBlockEncoding.ShuffleDeltaZstd, block[0]);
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
            byte[] block = new byte[] { (byte)DbnBlockEncoding.ShuffleDeltaZstd }.Concat(Compress(arranged)).ToArray();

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
            Assert.ThrowsException<InvalidDataException>(() => DbnBlock.ToDbn(new byte[] { (byte)DbnBlockEncoding.ShuffleDeltaZstd, 1, 2, 3, 4 }));
            Assert.ThrowsException<InvalidDataException>(() => DbnBlock.ToDbn(Array.Empty<byte>()));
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
