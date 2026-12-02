using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using Databento.CSharpApiClient.Caching.Cache;

using ZstdSharp;

namespace Databento.CSharpApiClient.Caching.Archive.DbnPack
{
    /// <summary>
    /// How a DbnPack file's block stores its symbol-day, named by the block's first byte so every block decodes on its own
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
        DeltaShuffleZstd = 1,
    }

    /// <summary>
    /// Encodes a symbol-day's DBN into a DbnPack file's block and back. Within a day file of one schema every record has the same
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
        /// The largest size a frame may state and still be decompressed into a buffer of that size; a larger one is decompressed as a
        /// stream, so a corrupt size cannot ask for an outsized buffer
        /// </summary>
        private const int MaxStatedSize = 1 << 30;

        /// <summary>
        /// The largest buffer rented from the shared pool; a larger one is allocated, so the pool does not keep it
        /// </summary>
        private const int MaxPooledSize = 16 << 20;

        /// <summary>
        /// Compressors and decompressors, taken by an encode or decode and given back after it, since one serves one call at a time; each
        /// pool keeps at most one a processor, however many calls ran at once
        /// </summary>
        private static readonly ZstdContextPool<Compressor> Compressors = new(() => new Compressor(CompressionLevel), Environment.ProcessorCount);

        private static readonly ZstdContextPool<Decompressor> Decompressors = new(() => new Decompressor(), Environment.ProcessorCount);

        /// <summary>
        /// Encodes a symbol-day's DBN into a block: delta-encoded and shuffled when its records are all of one size of 8-byte words, as they
        /// are within a schema, else zstd-compressed as it is
        /// </summary>
        /// <param name="dbn">The DBN bytes, uncompressed, header and records</param>
        /// <returns>The block, its first byte naming its encoding</returns>
        /// <exception cref="InvalidDataException">The bytes are no DBN</exception>
        public static byte[] FromDbn(byte[] dbn)
        {
            ArgumentNullException.ThrowIfNull(dbn);
            bool shuffled = TryFindRecords(dbn, out int start, out int size, out int count);
            byte[] rented = null;
            ReadOnlySpan<byte> arranged = dbn;
            if(shuffled)
            {
                rented = ArrayPool<byte>.Shared.Rent(dbn.Length);
                dbn.AsSpan(0, start).CopyTo(rented);
                Arrange(dbn.AsSpan(start), rented.AsSpan(start, dbn.Length - start), size, count);
                arranged = rented.AsSpan(0, dbn.Length);
            }

            Compressor compressor = Compressors.Rent();
            try
            {
                int bound = Compressor.GetCompressBound(arranged.Length);
                byte[] buffer = new byte[bound + 1];
                buffer[0] = (byte)(shuffled ? DbnBlockEncoding.DeltaShuffleZstd : DbnBlockEncoding.Zstd);
                int written = compressor.Wrap(arranged, buffer.AsSpan(1));
                byte[] block = buffer.AsSpan(0, written + 1).ToArray();
                Compressors.Return(compressor);
                return block;
            }
            catch
            {
                compressor.Dispose();
                throw;
            }
            finally
            {
                if(rented != null)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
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
                    return Decompress(body, pooled: false, out _, out _);
                case DbnBlockEncoding.DeltaShuffleZstd:
                    byte[] decompressed = Decompress(body, pooled: true, out int length, out bool rented);
                    try
                    {
                        ReadOnlySpan<byte> arranged = decompressed.AsSpan(0, length);
                        if(!TryFindRecords(arranged, out int start, out int size, out int count, arranged: true))
                        {
                            throw new InvalidDataException(Invariant($"A shuffled block's {length} bytes hold no records of one size."));
                        }

                        byte[] dbn = GC.AllocateUninitializedArray<byte>(length);
                        arranged[..start].CopyTo(dbn);
                        Restore(arranged[start..], dbn.AsSpan(start), size, count);
                        return dbn;
                    }
                    finally
                    {
                        if(rented)
                        {
                            ArrayPool<byte>.Shared.Return(decompressed);
                        }
                    }
                default:
                    throw new InvalidDataException(Invariant($"A block is of encoding {block[0]}, which this build does not know."));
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
        private static bool TryFindRecords(ReadOnlySpan<byte> dbn, out int start, out int size, out int count, bool arranged = false)
        {
            if(dbn.Length < PreludeLength || dbn[0] != (byte)'D' || dbn[1] != (byte)'B' || dbn[2] != (byte)'N')
            {
                throw new InvalidDataException("A day file's bytes are no DBN.");
            }

            uint metadataLength = BinaryPrimitives.ReadUInt32LittleEndian(dbn[4..]);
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
        /// Delta-encodes and shuffles records: byte b of record r's difference from record r - 1, taken 8 bytes at a time, goes to plane
        /// b, at r. Eight records are taken at once, each 8-byte word of them transposed as an 8 by 8 byte matrix, so a plane gets 8 bytes
        /// in one write; the last records, fewer than 8, go a byte at a time.
        /// </summary>
        /// <param name="records">The records, <paramref name="count"/> of <paramref name="size"/> bytes</param>
        /// <param name="planes">Where the planes go, as many bytes as the records</param>
        /// <param name="size">Bytes of each record, a whole number of 8-byte words</param>
        /// <param name="count">How many records there are</param>
        internal static void Arrange(ReadOnlySpan<byte> records, Span<byte> planes, int size, int count)
        {
            CheckLayout(records.Length, planes.Length, size, count);
            int words = size / sizeof(ulong);
            int full = BitConverter.IsLittleEndian ? count & ~7 : 0;
            ref byte source = ref MemoryMarshal.GetReference(records);
            ref byte target = ref MemoryMarshal.GetReference(planes);
            for(int r0 = 0; r0 < full; r0 += 8)
            {
                for(int w = 0; w < words; ++w)
                {
                    int o = (r0 * size) + (w * sizeof(ulong));
                    ulong previous = r0 == 0 ? 0 : Load(ref source, o - size);
                    ulong x0 = Load(ref source, o);
                    ulong x1 = Load(ref source, o + size);
                    ulong x2 = Load(ref source, o + (2 * size));
                    ulong x3 = Load(ref source, o + (3 * size));
                    ulong x4 = Load(ref source, o + (4 * size));
                    ulong x5 = Load(ref source, o + (5 * size));
                    ulong x6 = Load(ref source, o + (6 * size));
                    ulong x7 = Load(ref source, o + (7 * size));
                    ulong d0 = x0 - previous;
                    ulong d1 = x1 - x0;
                    ulong d2 = x2 - x1;
                    ulong d3 = x3 - x2;
                    ulong d4 = x4 - x3;
                    ulong d5 = x5 - x4;
                    ulong d6 = x6 - x5;
                    ulong d7 = x7 - x6;
                    Transpose(ref d0, ref d1, ref d2, ref d3, ref d4, ref d5, ref d6, ref d7);
                    int p = (w * sizeof(ulong) * count) + r0;
                    Store(ref target, p, d0);
                    Store(ref target, p + count, d1);
                    Store(ref target, p + (2 * count), d2);
                    Store(ref target, p + (3 * count), d3);
                    Store(ref target, p + (4 * count), d4);
                    Store(ref target, p + (5 * count), d5);
                    Store(ref target, p + (6 * count), d6);
                    Store(ref target, p + (7 * count), d7);
                }
            }

            for(int r = full; r < count; ++r)
            {
                for(int w = 0; w < words; ++w)
                {
                    int o = (r * size) + (w * sizeof(ulong));
                    ulong difference = BinaryPrimitives.ReadUInt64LittleEndian(records[o..]) - (r == 0 ? 0 : BinaryPrimitives.ReadUInt64LittleEndian(records[(o - size)..]));
                    for(int k = 0; k < sizeof(ulong); ++k)
                    {
                        planes[(((w * sizeof(ulong)) + k) * count) + r] = (byte)(difference >> (8 * k));
                    }
                }
            }
        }

        /// <summary>
        /// Undoes <see cref="Arrange"/>: unshuffles 8 records by 8 bytes at a time, adding up the differences as it goes; the last records,
        /// fewer than 8, go a byte at a time
        /// </summary>
        /// <param name="planes">The planes, as many bytes as the records</param>
        /// <param name="records">Where the records go, <paramref name="count"/> of <paramref name="size"/> bytes</param>
        /// <param name="size">Bytes of each record, a whole number of 8-byte words</param>
        /// <param name="count">How many records there are</param>
        internal static void Restore(ReadOnlySpan<byte> planes, Span<byte> records, int size, int count)
        {
            CheckLayout(planes.Length, records.Length, size, count);
            int words = size / sizeof(ulong);
            Span<ulong> sums = words <= 64 ? stackalloc ulong[words] : new ulong[words];
            sums.Clear();
            int full = BitConverter.IsLittleEndian ? count & ~7 : 0;
            ref byte source = ref MemoryMarshal.GetReference(planes);
            ref byte target = ref MemoryMarshal.GetReference(records);
            for(int r0 = 0; r0 < full; r0 += 8)
            {
                for(int w = 0; w < words; ++w)
                {
                    int p = (w * sizeof(ulong) * count) + r0;
                    ulong x0 = Load(ref source, p);
                    ulong x1 = Load(ref source, p + count);
                    ulong x2 = Load(ref source, p + (2 * count));
                    ulong x3 = Load(ref source, p + (3 * count));
                    ulong x4 = Load(ref source, p + (4 * count));
                    ulong x5 = Load(ref source, p + (5 * count));
                    ulong x6 = Load(ref source, p + (6 * count));
                    ulong x7 = Load(ref source, p + (7 * count));
                    Transpose(ref x0, ref x1, ref x2, ref x3, ref x4, ref x5, ref x6, ref x7);
                    int o = (r0 * size) + (w * sizeof(ulong));
                    ulong sum = sums[w];
                    sum += x0;
                    Store(ref target, o, sum);
                    sum += x1;
                    Store(ref target, o + size, sum);
                    sum += x2;
                    Store(ref target, o + (2 * size), sum);
                    sum += x3;
                    Store(ref target, o + (3 * size), sum);
                    sum += x4;
                    Store(ref target, o + (4 * size), sum);
                    sum += x5;
                    Store(ref target, o + (5 * size), sum);
                    sum += x6;
                    Store(ref target, o + (6 * size), sum);
                    sum += x7;
                    Store(ref target, o + (7 * size), sum);
                    sums[w] = sum;
                }
            }

            for(int r = full; r < count; ++r)
            {
                for(int w = 0; w < words; ++w)
                {
                    ulong difference = 0;
                    for(int k = 0; k < sizeof(ulong); ++k)
                    {
                        difference |= (ulong)planes[(((w * sizeof(ulong)) + k) * count) + r] << (8 * k);
                    }

                    sums[w] += difference;
                    BinaryPrimitives.WriteUInt64LittleEndian(records[((r * size) + (w * sizeof(ulong)))..], sums[w]);
                }
            }
        }

        /// <summary>
        /// Transposes an 8 by 8 byte matrix held as 8 little-endian words, row k in word k: byte i of word k goes to byte k of word i
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Transpose(ref ulong x0, ref ulong x1, ref ulong x2, ref ulong x3, ref ulong x4, ref ulong x5, ref ulong x6, ref ulong x7)
        {
            const ulong Halves = 0x00000000FFFFFFFFUL;
            const ulong Quarters = 0x0000FFFF0000FFFFUL;
            const ulong Bytes = 0x00FF00FF00FF00FFUL;
            ulong t;

            // swap the 4 by 4 blocks off the diagonal, then the 2 by 2 blocks within each, then the bytes within those
            t = ((x0 >> 32) ^ x4) & Halves; x0 ^= t << 32; x4 ^= t;
            t = ((x1 >> 32) ^ x5) & Halves; x1 ^= t << 32; x5 ^= t;
            t = ((x2 >> 32) ^ x6) & Halves; x2 ^= t << 32; x6 ^= t;
            t = ((x3 >> 32) ^ x7) & Halves; x3 ^= t << 32; x7 ^= t;
            t = ((x0 >> 16) ^ x2) & Quarters; x0 ^= t << 16; x2 ^= t;
            t = ((x1 >> 16) ^ x3) & Quarters; x1 ^= t << 16; x3 ^= t;
            t = ((x4 >> 16) ^ x6) & Quarters; x4 ^= t << 16; x6 ^= t;
            t = ((x5 >> 16) ^ x7) & Quarters; x5 ^= t << 16; x7 ^= t;
            t = ((x0 >> 8) ^ x1) & Bytes; x0 ^= t << 8; x1 ^= t;
            t = ((x2 >> 8) ^ x3) & Bytes; x2 ^= t << 8; x3 ^= t;
            t = ((x4 >> 8) ^ x5) & Bytes; x4 ^= t << 8; x5 ^= t;
            t = ((x6 >> 8) ^ x7) & Bytes; x6 ^= t << 8; x7 ^= t;
        }

        /// <summary>
        /// Checks that records and planes are each exactly <paramref name="count"/> records of <paramref name="size"/> bytes, a whole number
        /// of 8-byte words, or no records of size 0 for a day cached as empty, before the unchecked loads and stores of <see cref="Arrange"/>
        /// and <see cref="Restore"/> touch them
        /// </summary>
        private static void CheckLayout(int fromLength, int toLength, int size, int count)
        {
            if(size < 0 || size % sizeof(ulong) != 0 || (size == 0 && count != 0) || count < 0 || (long)size * count != fromLength || fromLength != toLength)
            {
                throw new ArgumentException(Invariant($"{count} records of {size} bytes do not fit {fromLength} and {toLength} bytes."));
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong Load(ref byte origin, int offset)
        {
            return Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref origin, offset));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Store(ref byte origin, int offset, ulong value)
        {
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref origin, offset), value);
        }

        /// <summary>
        /// Decompresses a zstd frame into a buffer as large as the size its header gives, or as a stream when the header gives none or one
        /// beyond <see cref="MaxStatedSize"/>. zstd itself fails a frame that holds more than that size, or other than a size it states.
        /// </summary>
        /// <param name="frame">The zstd frame</param>
        /// <param name="pooled">Whether the bytes may go into a buffer rented from the shared pool, rather than an array of exactly their
        /// length</param>
        /// <param name="length">How many bytes of the returned buffer hold the decompressed bytes</param>
        /// <param name="rented">Whether the returned buffer was rented from the shared pool, for the caller to return</param>
        /// <exception cref="InvalidDataException">The bytes are no zstd</exception>
        private static byte[] Decompress(ReadOnlySpan<byte> frame, bool pooled, out int length, out bool rented)
        {
            Decompressor decompressor = Decompressors.Rent();
            byte[] buffer = null;
            rented = false;
            try
            {
                ulong stated = StatedSize(frame);
                if(stated > 0 && stated <= MaxStatedSize)
                {
                    int capacity = (int)stated;
                    rented = pooled && capacity <= MaxPooledSize;
                    buffer = rented ? ArrayPool<byte>.Shared.Rent(capacity) : GC.AllocateUninitializedArray<byte>(capacity);
                    length = decompressor.Unwrap(frame, buffer.AsSpan(0, capacity));
                    if(!pooled && length != capacity)
                    {
                        buffer = buffer.AsSpan(0, length).ToArray();
                    }
                }
                else
                {
                    using MemoryStream source = new(frame.ToArray(), writable: false);
                    using DecompressionStream zstd = new(source, decompressor, 65536, checkEndOfStream: true, preserveDecompressor: true, leaveOpen: true);
                    using MemoryStream target = new();
                    zstd.CopyTo(target);
                    length = (int)target.Length;
                    buffer = target.ToArray();
                }

                Decompressors.Return(decompressor);
                return buffer;
            }
            catch(Exception ex)
            {
                // never given back: a decompressor a stream failed on fails the next stream too
                decompressor.Dispose();
                if(rented)
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                    rented = false;
                }

                if(ex is ZstdException || ex is EndOfStreamException)
                {
                    throw new InvalidDataException(Invariant($"A block is no zstd: {ex.Message}"), ex);
                }

                throw;
            }
        }

        /// <summary>
        /// Gets the size a zstd frame's header gives for its content, or 0 when its header cannot be read
        /// </summary>
        private static ulong StatedSize(ReadOnlySpan<byte> frame)
        {
            try
            {
                return Decompressor.GetDecompressedSize(frame);
            }
            catch(ZstdException)
            {
                // no size to go by: the stream finds out how many bytes there are, or that the bytes are no zstd
                return 0;
            }
        }
    }
}
