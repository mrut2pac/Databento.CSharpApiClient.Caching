using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;

using ZstdSharp;

namespace Databento.CSharpApiClient.Caching.Archive.DbnBlocks
{
    /// <summary>
    /// How a DBN blocks archive file's block stores its symbol-day, named by the block's first byte so every block decodes on its own
    /// </summary>
    internal enum DbnBlockEncoding : byte
    {
        /// <summary>
        /// zstd-compressed DBN, as a day file holds it: for a day whose records are not all of one size of 8-byte words.
        /// </summary>
        Zstd = 0,

        /// <summary>
        /// The DBN header as it is, then each record replaced by its difference from the previous one, 8 bytes at a time, the records
        /// then stored byte by byte (all their first bytes, then all their second bytes, and so on), all of it zstd-compressed.
        /// </summary>
        ShuffleDeltaZstd = 1,
    }

    /// <summary>
    /// Encodes a symbol-day's DBN into a DBN blocks archive file's block and back. Within a day file of one schema every record has the same
    /// size, and most of its fields are constant or step evenly from one record to the next, so the differences between records are
    /// mostly zeros, and stored byte by byte they come out as long runs zstd stores in a few bytes. The encoding knows no schema's fields
    /// and gives back the exact DBN bytes.
    /// </summary>
    internal static class DbnBlock
    {
        /// <summary>
        /// The zstd level blocks are written at, the level the cache writes day files at
        /// </summary>
        public const int CompressionLevel = 3;

        /// <summary>
        /// Bytes of a DBN file before its metadata: "DBN", the version, and the metadata's length
        /// </summary>
        private const int PreludeLength = 8;

        /// <summary>
        /// The largest size a zstd frame's header is trusted with for one allocation; a larger day is decompressed as a stream
        /// </summary>
        private const ulong MaxKnownSize = 256UL << 20;

        /// <summary>
        /// Compressors and decompressors, taken by an encode or decode and put back after it, since one serves one call at a time
        /// </summary>
        private static readonly ConcurrentBag<Compressor> Compressors = new();

        private static readonly ConcurrentBag<Decompressor> Decompressors = new();

        /// <summary>
        /// Encodes a day file into a block: shuffled and delta-encoded when its records are all of one size of 8-byte words, as they are
        /// within a schema, else the day file as it is
        /// </summary>
        /// <param name="dayFile">The day file's bytes, zstd-compressed DBN, as the cache writes them</param>
        /// <returns>The block, its first byte naming its encoding</returns>
        /// <exception cref="InvalidDataException">The day file is no zstd-compressed DBN</exception>
        public static byte[] FromDayFile(ReadOnlySpan<byte> dayFile)
        {
            byte[] dbn = Decompress(dayFile);
            if(!TryFindRecords(dbn, out _, out _, out _))
            {
                byte[] block = new byte[dayFile.Length + 1];
                block[0] = (byte)DbnBlockEncoding.Zstd;
                dayFile.CopyTo(block.AsSpan(1));
                return block;
            }

            return FromDbn(dbn);
        }

        /// <summary>
        /// Encodes a symbol-day's DBN into a block: shuffled and delta-encoded when its records are all of one size of 8-byte words, as they
        /// are within a schema, else zstd-compressed as it is
        /// </summary>
        /// <param name="dbn">The DBN bytes, uncompressed, header and records</param>
        /// <returns>The block, its first byte naming its encoding</returns>
        /// <exception cref="InvalidDataException">The bytes are no DBN</exception>
        public static byte[] FromDbn(byte[] dbn)
        {
            ArgumentNullException.ThrowIfNull(dbn);
            bool shuffled = TryFindRecords(dbn, out int start, out int size, out int count);
            byte[] arranged = shuffled ? Arrange(dbn, start, size, count) : dbn;
            Compressor compressor = Compressors.TryTake(out Compressor pooled) ? pooled : new Compressor(CompressionLevel);
            try
            {
                int bound = Compressor.GetCompressBound(arranged.Length);
                byte[] buffer = new byte[bound + 1];
                buffer[0] = (byte)(shuffled ? DbnBlockEncoding.ShuffleDeltaZstd : DbnBlockEncoding.Zstd);
                int written = compressor.Wrap(arranged, buffer.AsSpan(1));
                Compressors.Add(compressor);
                return buffer.AsSpan(0, written + 1).ToArray();
            }
            catch
            {
                compressor.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Decodes a block back into its symbol-day's DBN, uncompressed
        /// </summary>
        /// <returns>The DBN bytes, header and records, as the day file holds them</returns>
        /// <exception cref="InvalidDataException">The block is of an encoding this build does not know, or does not decode</exception>
        public static byte[] ToDbn(ReadOnlySpan<byte> block)
        {
            if(block.IsEmpty)
            {
                throw new InvalidDataException("A block is empty.");
            }

            ReadOnlySpan<byte> body = block[1..];
            switch((DbnBlockEncoding)block[0])
            {
                case DbnBlockEncoding.Zstd:
                    return Decompress(body);
                case DbnBlockEncoding.ShuffleDeltaZstd:
                    byte[] arranged = Decompress(body);
                    if(!TryFindRecords(arranged, out int start, out int size, out int count, arranged: true))
                    {
                        throw new InvalidDataException(Invariant($"A shuffled block's {arranged.Length} bytes hold no records of one size."));
                    }

                    return Restore(arranged, start, size, count);
                default:
                    throw new InvalidDataException(Invariant($"A block is of encoding {block[0]}, which this build does not know."));
            }
        }

        /// <summary>
        /// Gets a block back as the day file the cache would write for its symbol-day, zstd-compressed DBN
        /// </summary>
        /// <exception cref="InvalidDataException">The block is of an encoding this build does not know, or does not decode</exception>
        public static byte[] ToDayFile(ReadOnlySpan<byte> block)
        {
            if(!block.IsEmpty && block[0] == (byte)DbnBlockEncoding.Zstd)
            {
                return block[1..].ToArray();
            }

            byte[] dbn = ToDbn(block);
            Compressor compressor = Compressors.TryTake(out Compressor pooled) ? pooled : new Compressor(CompressionLevel);
            try
            {
                byte[] dayFile = compressor.Wrap(dbn).ToArray();
                Compressors.Add(compressor);
                return dayFile;
            }
            catch
            {
                compressor.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Finds a DBN's records: where they start, the size of each and how many. They need to be all of one size, a whole number of
        /// 8-byte words, as a schema's records are.
        /// </summary>
        /// <param name="dbn">The DBN bytes, uncompressed</param>
        /// <param name="start">Where the records start, after the header</param>
        /// <param name="size">Bytes of each record</param>
        /// <param name="count">How many records there are</param>
        /// <param name="arranged">Whether the records are shuffled: the first record's length is then still the first byte of the
        /// records, but the other records' lengths are not where a record's would be</param>
        /// <returns><c>true</c> when the bytes are DBN of records of one size, or of none</returns>
        /// <exception cref="InvalidDataException">The bytes are no DBN</exception>
        private static bool TryFindRecords(byte[] dbn, out int start, out int size, out int count, bool arranged = false)
        {
            if(dbn.Length < PreludeLength || dbn[0] != (byte)'D' || dbn[1] != (byte)'B' || dbn[2] != (byte)'N')
            {
                throw new InvalidDataException("A day file's bytes are no DBN.");
            }

            uint metadataLength = BinaryPrimitives.ReadUInt32LittleEndian(dbn.AsSpan(4));
            start = 0;
            size = 0;
            count = 0;
            if(metadataLength > (uint)(dbn.Length - PreludeLength))
            {
                throw new InvalidDataException(Invariant($"A DBN of {dbn.Length} bytes claims {metadataLength} bytes of metadata."));
            }

            start = PreludeLength + (int)metadataLength;
            int body = dbn.Length - start;
            if(body == 0)
            {
                return true;
            }

            // a record's first byte is its length in 4-byte units
            size = dbn[start] * 4;
            if(size == 0 || size % sizeof(ulong) != 0 || body % size != 0)
            {
                return false;
            }

            count = body / size;
            if(!arranged)
            {
                for(int at = start; at < dbn.Length; at += size)
                {
                    if(dbn[at] * 4 != size)
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        /// <summary>
        /// Delta-encodes and shuffles a DBN's records, its header kept as it is
        /// </summary>
        private static byte[] Arrange(byte[] dbn, int start, int size, int count)
        {
            byte[] arranged = new byte[dbn.Length];
            dbn.AsSpan(0, start).CopyTo(arranged);
            ReadOnlySpan<byte> records = dbn.AsSpan(start);
            Span<byte> difference = stackalloc byte[size];
            for(int r = 0; r < count; ++r)
            {
                ReadOnlySpan<byte> record = records.Slice(r * size, size);
                if(r == 0)
                {
                    record.CopyTo(difference);
                }
                else
                {
                    ReadOnlySpan<byte> previous = records.Slice((r - 1) * size, size);
                    for(int w = 0; w < size; w += sizeof(ulong))
                    {
                        ulong value = BinaryPrimitives.ReadUInt64LittleEndian(record[w..]) - BinaryPrimitives.ReadUInt64LittleEndian(previous[w..]);
                        BinaryPrimitives.WriteUInt64LittleEndian(difference[w..], value);
                    }
                }

                // byte b of record r goes to plane b, at r
                for(int b = 0; b < size; ++b)
                {
                    arranged[start + (b * count) + r] = difference[b];
                }
            }

            return arranged;
        }

        /// <summary>
        /// Undoes <see cref="Arrange"/>
        /// </summary>
        private static byte[] Restore(byte[] arranged, int start, int size, int count)
        {
            byte[] dbn = new byte[arranged.Length];
            arranged.AsSpan(0, start).CopyTo(dbn);
            Span<byte> records = dbn.AsSpan(start);
            for(int r = 0; r < count; ++r)
            {
                Span<byte> record = records.Slice(r * size, size);
                for(int b = 0; b < size; ++b)
                {
                    record[b] = arranged[start + (b * count) + r];
                }

                if(r > 0)
                {
                    ReadOnlySpan<byte> previous = records.Slice((r - 1) * size, size);
                    for(int w = 0; w < size; w += sizeof(ulong))
                    {
                        ulong value = BinaryPrimitives.ReadUInt64LittleEndian(record[w..]) + BinaryPrimitives.ReadUInt64LittleEndian(previous[w..]);
                        BinaryPrimitives.WriteUInt64LittleEndian(record[w..], value);
                    }
                }
            }

            return dbn;
        }

        /// <exception cref="InvalidDataException">The bytes are no zstd</exception>
        private static byte[] Decompress(ReadOnlySpan<byte> compressed)
        {
            Decompressor decompressor = Decompressors.TryTake(out Decompressor pooled) ? pooled : new Decompressor();
            try
            {
                ulong known = Decompressor.GetDecompressedSize(compressed);
                byte[] dbn;
                if(known > 0 && known <= MaxKnownSize)
                {
                    dbn = decompressor.Unwrap(compressed, (int)known).ToArray();
                }
                else
                {
                    // a frame written as a stream does not record its size
                    using MemoryStream source = new(compressed.ToArray(), writable: false);
                    using DecompressionStream zstd = new(source, decompressor, 65536, checkEndOfStream: true, preserveDecompressor: true, leaveOpen: true);
                    using MemoryStream target = new();
                    zstd.CopyTo(target);
                    dbn = target.ToArray();
                }

                Decompressors.Add(decompressor);
                return dbn;
            }
            catch(Exception ex) when(ex is ZstdException || ex is EndOfStreamException)
            {
                decompressor.Dispose();
                throw new InvalidDataException(Invariant($"A block is no zstd: {ex.Message}"), ex);
            }
            catch
            {
                decompressor.Dispose();
                throw;
            }
        }
    }
}
