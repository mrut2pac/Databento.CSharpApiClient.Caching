using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.CompilerServices;

using ZstdSharp;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// A prototype of a faster codec for the DbnBlock encoding (issue #71), giving the same bytes as <c>DbnBlock</c>: the records' delta
    /// and shuffle done 8 records and 8 bytes at a time, with an 8 by 8 byte transpose in registers, the delta's sum fused with it, and
    /// zstd decompressed straight into a buffer of the frame's declared size rather than through a stream.
    /// </summary>
    internal static class FastBlock
    {
        private const int PreludeLength = 8;

        private static readonly ConcurrentDictionary<int, ConcurrentBag<Compressor>> Compressors = new();

        private static readonly ConcurrentBag<Decompressor> Decompressors = new();

        /// <summary>
        /// Encodes DBN into a block, as <c>DbnBlock.FromDbn</c> does, at a zstd level
        /// </summary>
        public static byte[] FromDbn(ReadOnlySpan<byte> dbn, int level = 3)
        {
            bool shuffled = TryFindRecords(dbn, out int start, out int size, out int count, arranged: false);
            byte[] rented = null;
            ReadOnlySpan<byte> arranged = dbn;
            if(shuffled)
            {
                rented = ArrayPool<byte>.Shared.Rent(dbn.Length);
                Arrange(dbn, rented.AsSpan(0, dbn.Length), start, size, count);
                arranged = rented.AsSpan(0, dbn.Length);
            }

            ConcurrentBag<Compressor> bag = Compressors.GetOrAdd(level, _ => new ConcurrentBag<Compressor>());
            Compressor compressor = bag.TryTake(out Compressor pooled) ? pooled : new Compressor(level);
            try
            {
                byte[] buffer = new byte[Compressor.GetCompressBound(arranged.Length) + 1];
                buffer[0] = (byte)(shuffled ? 1 : 0);
                int written = compressor.Wrap(arranged, buffer.AsSpan(1));
                return buffer.AsSpan(0, written + 1).ToArray();
            }
            finally
            {
                bag.Add(compressor);
                if(rented != null)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        /// <summary>
        /// Decodes a block back into its DBN, as <c>DbnBlock.ToDbn</c> does
        /// </summary>
        public static byte[] ToDbn(ReadOnlySpan<byte> block)
        {
            byte[] decompressed = Decompress(block[1..], out int length);
            try
            {
                if(block[0] == 0)
                {
                    return decompressed.AsSpan(0, length).ToArray();
                }

                ReadOnlySpan<byte> arranged = decompressed.AsSpan(0, length);
                if(!TryFindRecords(arranged, out int start, out int size, out int count, arranged: true))
                {
                    throw new InvalidDataException("A shuffled block holds no records of one size.");
                }

                byte[] dbn = GC.AllocateUninitializedArray<byte>(length);
                arranged[..start].CopyTo(dbn);
                Restore(arranged[start..], dbn.AsSpan(start), size, count);
                return dbn;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(decompressed);
            }
        }

        /// <summary>
        /// Decodes a slice's block, DBN of no metadata, and gives back a DBN of <paramref name="header"/> and the slice's records
        /// </summary>
        public static byte[] ToDbnWithHeader(ReadOnlySpan<byte> block, ReadOnlySpan<byte> header)
        {
            byte[] decompressed = Decompress(block[1..], out int length);
            try
            {
                ReadOnlySpan<byte> arranged = decompressed.AsSpan(0, length);
                if(!TryFindRecords(arranged, out int start, out int size, out int count, arranged: block[0] == 1))
                {
                    throw new InvalidDataException("A slice block holds no records of one size.");
                }

                byte[] dbn = GC.AllocateUninitializedArray<byte>(header.Length + (size * count));
                header.CopyTo(dbn);
                if(block[0] == 1)
                {
                    Restore(arranged[start..], dbn.AsSpan(header.Length), size, count);
                }
                else
                {
                    arranged[start..].CopyTo(dbn.AsSpan(header.Length));
                }

                return dbn;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(decompressed);
            }
        }

        /// <summary>
        /// Decompresses a zstd frame into a pooled buffer of its declared size, or through a stream when it declares none
        /// </summary>
        public static byte[] Decompress(ReadOnlySpan<byte> frame, out int length)
        {
            ulong declared = Decompressor.GetDecompressedSize(frame);
            Decompressor decompressor = Decompressors.TryTake(out Decompressor pooled) ? pooled : new Decompressor();
            try
            {
                if(declared > 0 && declared < 1UL << 30)
                {
                    byte[] buffer = ArrayPool<byte>.Shared.Rent((int)declared);
                    length = decompressor.Unwrap(frame, buffer.AsSpan(0, (int)declared));
                    if(length != (int)declared)
                    {
                        throw new InvalidDataException("A frame decompressed to another size than it declares.");
                    }

                    return buffer;
                }

                using MemoryStream source = new(frame.ToArray(), writable: false);
                using DecompressionStream zstd = new(source, decompressor, 65536, checkEndOfStream: true, preserveDecompressor: true, leaveOpen: true);
                using MemoryStream target = new();
                zstd.CopyTo(target);
                length = (int)target.Length;
                byte[] copy = ArrayPool<byte>.Shared.Rent(length);
                target.GetBuffer().AsSpan(0, length).CopyTo(copy);
                return copy;
            }
            finally
            {
                Decompressors.Add(decompressor);
            }
        }

        /// <summary>
        /// Delta-encodes and shuffles records: plane b, at r, gets byte b of record r minus record r-1, as 8-byte words
        /// </summary>
        public static void Arrange(ReadOnlySpan<byte> dbn, Span<byte> arranged, int start, int size, int count)
        {
            dbn[..start].CopyTo(arranged);
            ReadOnlySpan<byte> records = dbn[start..];
            Span<byte> planes = arranged[start..];
            int words = size / 8;
            int full = count & ~7;
            ref byte rec = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(records);
            ref byte pl = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(planes);
            for(int r0 = 0; r0 < full; r0 += 8)
            {
                for(int w = 0; w < words; ++w)
                {
                    int o = (r0 * size) + (w * 8);
                    ulong previous = r0 == 0 ? 0 : Load(ref rec, o - size);
                    ulong x0 = Load(ref rec, o);
                    ulong x1 = Load(ref rec, o + size);
                    ulong x2 = Load(ref rec, o + (2 * size));
                    ulong x3 = Load(ref rec, o + (3 * size));
                    ulong x4 = Load(ref rec, o + (4 * size));
                    ulong x5 = Load(ref rec, o + (5 * size));
                    ulong x6 = Load(ref rec, o + (6 * size));
                    ulong x7 = Load(ref rec, o + (7 * size));
                    ulong d0 = x0 - previous;
                    ulong d1 = x1 - x0;
                    ulong d2 = x2 - x1;
                    ulong d3 = x3 - x2;
                    ulong d4 = x4 - x3;
                    ulong d5 = x5 - x4;
                    ulong d6 = x6 - x5;
                    ulong d7 = x7 - x6;
                    Transpose(ref d0, ref d1, ref d2, ref d3, ref d4, ref d5, ref d6, ref d7);
                    int p = (w * 8 * count) + r0;
                    Store(ref pl, p, d0);
                    Store(ref pl, p + count, d1);
                    Store(ref pl, p + (2 * count), d2);
                    Store(ref pl, p + (3 * count), d3);
                    Store(ref pl, p + (4 * count), d4);
                    Store(ref pl, p + (5 * count), d5);
                    Store(ref pl, p + (6 * count), d6);
                    Store(ref pl, p + (7 * count), d7);
                }
            }

            for(int r = full; r < count; ++r)
            {
                for(int w = 0; w < words; ++w)
                {
                    int o = (r * size) + (w * 8);
                    ulong d = BinaryPrimitives.ReadUInt64LittleEndian(records[o..]) - (r == 0 ? 0 : BinaryPrimitives.ReadUInt64LittleEndian(records[(o - size)..]));
                    for(int k = 0; k < 8; ++k)
                    {
                        planes[(((w * 8) + k) * count) + r] = (byte)(d >> (8 * k));
                    }
                }
            }
        }

        /// <summary>
        /// Undoes <see cref="Arrange"/>: unshuffles 8 records by 8 bytes at a time and adds up the deltas as it goes
        /// </summary>
        public static void Restore(ReadOnlySpan<byte> planes, Span<byte> records, int size, int count)
        {
            int words = size / 8;
            Span<ulong> sums = stackalloc ulong[words];
            sums.Clear();
            int full = count & ~7;
            ref byte pl = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(planes);
            ref byte rec = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(records);
            for(int r0 = 0; r0 < full; r0 += 8)
            {
                for(int w = 0; w < words; ++w)
                {
                    int p = (w * 8 * count) + r0;
                    ulong x0 = Load(ref pl, p);
                    ulong x1 = Load(ref pl, p + count);
                    ulong x2 = Load(ref pl, p + (2 * count));
                    ulong x3 = Load(ref pl, p + (3 * count));
                    ulong x4 = Load(ref pl, p + (4 * count));
                    ulong x5 = Load(ref pl, p + (5 * count));
                    ulong x6 = Load(ref pl, p + (6 * count));
                    ulong x7 = Load(ref pl, p + (7 * count));
                    Transpose(ref x0, ref x1, ref x2, ref x3, ref x4, ref x5, ref x6, ref x7);
                    int o = (r0 * size) + (w * 8);
                    ulong s = sums[w];
                    s += x0;
                    Store(ref rec, o, s);
                    s += x1;
                    Store(ref rec, o + size, s);
                    s += x2;
                    Store(ref rec, o + (2 * size), s);
                    s += x3;
                    Store(ref rec, o + (3 * size), s);
                    s += x4;
                    Store(ref rec, o + (4 * size), s);
                    s += x5;
                    Store(ref rec, o + (5 * size), s);
                    s += x6;
                    Store(ref rec, o + (6 * size), s);
                    s += x7;
                    Store(ref rec, o + (7 * size), s);
                    sums[w] = s;
                }
            }

            for(int r = full; r < count; ++r)
            {
                for(int w = 0; w < words; ++w)
                {
                    ulong d = 0;
                    for(int k = 0; k < 8; ++k)
                    {
                        d |= (ulong)planes[(((w * 8) + k) * count) + r] << (8 * k);
                    }

                    sums[w] += d;
                    BinaryPrimitives.WriteUInt64LittleEndian(records[((r * size) + (w * 8))..], sums[w]);
                }
            }
        }

        /// <summary>
        /// Finds a DBN's records, as <c>DbnBlock</c> does
        /// </summary>
        public static bool TryFindRecords(ReadOnlySpan<byte> dbn, out int start, out int size, out int count, bool arranged)
        {
            if(dbn.Length < PreludeLength || dbn[0] != (byte)'D' || dbn[1] != (byte)'B' || dbn[2] != (byte)'N')
            {
                throw new InvalidDataException("No DBN.");
            }

            start = PreludeLength + (int)BinaryPrimitives.ReadUInt32LittleEndian(dbn[4..]);
            size = 0;
            count = 0;
            int body = dbn.Length - start;
            if(body == 0)
            {
                return true;
            }

            size = dbn[start] * 4;
            if(size == 0 || size % 8 != 0 || body % size != 0)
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
        /// Transposes an 8 by 8 byte matrix held as 8 little-endian words, row k in word k: byte i of word k goes to byte k of word i
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Transpose(ref ulong x0, ref ulong x1, ref ulong x2, ref ulong x3, ref ulong x4, ref ulong x5, ref ulong x6, ref ulong x7)
        {
            const ulong m32 = 0x00000000FFFFFFFFUL;
            const ulong m16 = 0x0000FFFF0000FFFFUL;
            const ulong m8 = 0x00FF00FF00FF00FFUL;
            ulong t;
            t = ((x0 >> 32) ^ x4) & m32; x0 ^= t << 32; x4 ^= t;
            t = ((x1 >> 32) ^ x5) & m32; x1 ^= t << 32; x5 ^= t;
            t = ((x2 >> 32) ^ x6) & m32; x2 ^= t << 32; x6 ^= t;
            t = ((x3 >> 32) ^ x7) & m32; x3 ^= t << 32; x7 ^= t;
            t = ((x0 >> 16) ^ x2) & m16; x0 ^= t << 16; x2 ^= t;
            t = ((x1 >> 16) ^ x3) & m16; x1 ^= t << 16; x3 ^= t;
            t = ((x4 >> 16) ^ x6) & m16; x4 ^= t << 16; x6 ^= t;
            t = ((x5 >> 16) ^ x7) & m16; x5 ^= t << 16; x7 ^= t;
            t = ((x0 >> 8) ^ x1) & m8; x0 ^= t << 8; x1 ^= t;
            t = ((x2 >> 8) ^ x3) & m8; x2 ^= t << 8; x3 ^= t;
            t = ((x4 >> 8) ^ x5) & m8; x4 ^= t << 8; x5 ^= t;
            t = ((x6 >> 8) ^ x7) & m8; x6 ^= t << 8; x7 ^= t;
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
    }
}
