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
        /// The largest bound on a frame's decompressed size that is still decompressed into a buffer of that size; a frame of a larger one is
        /// decompressed as a stream, so a corrupt size cannot ask for an outsized buffer
        /// </summary>
        private const int MaxDecompressedSizeBound = 1 << 30;

        /// <summary>
        /// The largest buffer rented from the shared pool; a larger one is allocated, so the pool does not keep it
        /// </summary>
        private const int MaxPooledBufferSize = 16 << 20;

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
        /// <param name="dbnBytes">The DBN bytes, uncompressed, header and records</param>
        /// <returns>The block, its first byte naming its encoding</returns>
        /// <exception cref="InvalidDataException">The bytes are no DBN</exception>
        public static byte[] FromDbn(byte[] dbnBytes)
        {
            ArgumentNullException.ThrowIfNull(dbnBytes);
            bool isShuffled = TryFindRecords(dbnBytes, out int recordsOffset, out int recordSize, out int recordCount);
            byte[] rentedArrangedBuffer = null;
            ReadOnlySpan<byte> bytesToCompress = dbnBytes;
            if(isShuffled)
            {
                rentedArrangedBuffer = ArrayPool<byte>.Shared.Rent(dbnBytes.Length);
                dbnBytes.AsSpan(0, recordsOffset).CopyTo(rentedArrangedBuffer);
                DeltaEncodeAndShuffle(dbnBytes.AsSpan(recordsOffset), rentedArrangedBuffer.AsSpan(recordsOffset, dbnBytes.Length - recordsOffset), recordSize, recordCount);
                bytesToCompress = rentedArrangedBuffer.AsSpan(0, dbnBytes.Length);
            }

            Compressor compressor = Compressors.Rent();
            try
            {
                int maxCompressedLength = Compressor.GetCompressBound(bytesToCompress.Length);
                byte[] blockBuffer = new byte[maxCompressedLength + 1];
                blockBuffer[0] = (byte)(isShuffled ? DbnBlockEncoding.DeltaShuffleZstd : DbnBlockEncoding.Zstd);
                int compressedLength = compressor.Wrap(bytesToCompress, blockBuffer.AsSpan(1));
                byte[] block = blockBuffer.AsSpan(0, compressedLength + 1).ToArray();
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
                if(rentedArrangedBuffer != null)
                {
                    ArrayPool<byte>.Shared.Return(rentedArrangedBuffer);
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

            ReadOnlySpan<byte> frameBytes = block[1..];
            switch((DbnBlockEncoding)block[0])
            {
                case DbnBlockEncoding.Zstd:
                    return DecompressZstdFrame(frameBytes, allowPooledBuffer: false, out _, out _);
                case DbnBlockEncoding.DeltaShuffleZstd:
                    byte[] arrangedBuffer = DecompressZstdFrame(frameBytes, allowPooledBuffer: true, out int arrangedLength, out bool arrangedBufferRented);
                    try
                    {
                        ReadOnlySpan<byte> arrangedBytes = arrangedBuffer.AsSpan(0, arrangedLength);
                        if(!TryFindRecords(arrangedBytes, out int recordsOffset, out int recordSize, out int recordCount, isShuffled: true))
                        {
                            throw new InvalidDataException(Invariant($"A shuffled block's {arrangedLength} bytes hold no records of one size."));
                        }

                        byte[] dbnBytes = GC.AllocateUninitializedArray<byte>(arrangedLength);
                        arrangedBytes[..recordsOffset].CopyTo(dbnBytes);
                        UnshuffleAndDeltaDecode(arrangedBytes[recordsOffset..], dbnBytes.AsSpan(recordsOffset), recordSize, recordCount);
                        return dbnBytes;
                    }
                    finally
                    {
                        if(arrangedBufferRented)
                        {
                            ArrayPool<byte>.Shared.Return(arrangedBuffer);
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
        /// <param name="dbnBytes">The DBN bytes, uncompressed</param>
        /// <param name="recordsOffset">Where the records start, after the header</param>
        /// <param name="recordSize">Bytes of each record</param>
        /// <param name="recordCount">How many records there are</param>
        /// <param name="isShuffled">Whether the records are shuffled: the first record's length is then still the first byte of the
        /// records, but the other records' lengths are not where a record's would be</param>
        /// <returns><c>true</c> when the bytes are DBN of records of one size, or of none</returns>
        /// <exception cref="InvalidDataException">The bytes are no DBN</exception>
        private static bool TryFindRecords(ReadOnlySpan<byte> dbnBytes, out int recordsOffset, out int recordSize, out int recordCount, bool isShuffled = false)
        {
            if(dbnBytes.Length < PreludeLength || dbnBytes[0] != (byte)'D' || dbnBytes[1] != (byte)'B' || dbnBytes[2] != (byte)'N')
            {
                throw new InvalidDataException("A day file's bytes are no DBN.");
            }

            uint metadataLength = BinaryPrimitives.ReadUInt32LittleEndian(dbnBytes[4..]);
            recordsOffset = 0;
            recordSize = 0;
            recordCount = 0;
            if(metadataLength > (uint)(dbnBytes.Length - PreludeLength))
            {
                throw new InvalidDataException(Invariant($"A DBN of {dbnBytes.Length} bytes claims {metadataLength} bytes of metadata."));
            }

            recordsOffset = PreludeLength + (int)metadataLength;
            int recordsLength = dbnBytes.Length - recordsOffset;
            if(recordsLength == 0)
            {
                return true;
            }

            // a record's first byte is its length in 4-byte units
            recordSize = dbnBytes[recordsOffset] * 4;
            if(recordSize == 0 || recordSize % sizeof(ulong) != 0 || recordsLength % recordSize != 0)
            {
                return false;
            }

            recordCount = recordsLength / recordSize;
            if(!isShuffled)
            {
                for(int at = recordsOffset; at < dbnBytes.Length; at += recordSize)
                {
                    if(dbnBytes[at] * 4 != recordSize)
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
        /// <param name="records">The records, <paramref name="recordCount"/> of <paramref name="recordSize"/> bytes</param>
        /// <param name="planes">Where the planes go, as many bytes as the records</param>
        /// <param name="recordSize">Bytes of each record, a whole number of 8-byte words</param>
        /// <param name="recordCount">How many records there are</param>
        internal static void DeltaEncodeAndShuffle(ReadOnlySpan<byte> records, Span<byte> planes, int recordSize, int recordCount)
        {
            CheckLayout(records.Length, planes.Length, recordSize, recordCount);
            int wordsPerRecord = recordSize / sizeof(ulong);
            int recordsInGroupsOf8 = BitConverter.IsLittleEndian ? recordCount & ~7 : 0;
            ref byte source = ref MemoryMarshal.GetReference(records);
            ref byte target = ref MemoryMarshal.GetReference(planes);
            for(int r0 = 0; r0 < recordsInGroupsOf8; r0 += 8)
            {
                for(int w = 0; w < wordsPerRecord; ++w)
                {
                    int recordWordOffset = (r0 * recordSize) + (w * sizeof(ulong));
                    ulong previous = r0 == 0 ? 0 : Load(ref source, recordWordOffset - recordSize);
                    ulong x0 = Load(ref source, recordWordOffset);
                    ulong x1 = Load(ref source, recordWordOffset + recordSize);
                    ulong x2 = Load(ref source, recordWordOffset + (2 * recordSize));
                    ulong x3 = Load(ref source, recordWordOffset + (3 * recordSize));
                    ulong x4 = Load(ref source, recordWordOffset + (4 * recordSize));
                    ulong x5 = Load(ref source, recordWordOffset + (5 * recordSize));
                    ulong x6 = Load(ref source, recordWordOffset + (6 * recordSize));
                    ulong x7 = Load(ref source, recordWordOffset + (7 * recordSize));
                    ulong d0 = x0 - previous;
                    ulong d1 = x1 - x0;
                    ulong d2 = x2 - x1;
                    ulong d3 = x3 - x2;
                    ulong d4 = x4 - x3;
                    ulong d5 = x5 - x4;
                    ulong d6 = x6 - x5;
                    ulong d7 = x7 - x6;
                    Transpose(ref d0, ref d1, ref d2, ref d3, ref d4, ref d5, ref d6, ref d7);
                    int planeOffset = (w * sizeof(ulong) * recordCount) + r0;
                    Store(ref target, planeOffset, d0);
                    Store(ref target, planeOffset + recordCount, d1);
                    Store(ref target, planeOffset + (2 * recordCount), d2);
                    Store(ref target, planeOffset + (3 * recordCount), d3);
                    Store(ref target, planeOffset + (4 * recordCount), d4);
                    Store(ref target, planeOffset + (5 * recordCount), d5);
                    Store(ref target, planeOffset + (6 * recordCount), d6);
                    Store(ref target, planeOffset + (7 * recordCount), d7);
                }
            }

            for(int r = recordsInGroupsOf8; r < recordCount; ++r)
            {
                for(int w = 0; w < wordsPerRecord; ++w)
                {
                    int recordWordOffset = (r * recordSize) + (w * sizeof(ulong));
                    ulong difference = BinaryPrimitives.ReadUInt64LittleEndian(records[recordWordOffset..]) - (r == 0 ? 0 : BinaryPrimitives.ReadUInt64LittleEndian(records[(recordWordOffset - recordSize)..]));
                    for(int k = 0; k < sizeof(ulong); ++k)
                    {
                        planes[(((w * sizeof(ulong)) + k) * recordCount) + r] = (byte)(difference >> (8 * k));
                    }
                }
            }
        }

        /// <summary>
        /// Undoes <see cref="DeltaEncodeAndShuffle"/>: unshuffles 8 records by 8 bytes at a time, adding up the differences as it goes; the
        /// last records, fewer than 8, go a byte at a time
        /// </summary>
        /// <param name="planes">The planes, as many bytes as the records</param>
        /// <param name="records">Where the records go, <paramref name="recordCount"/> of <paramref name="recordSize"/> bytes</param>
        /// <param name="recordSize">Bytes of each record, a whole number of 8-byte words</param>
        /// <param name="recordCount">How many records there are</param>
        internal static void UnshuffleAndDeltaDecode(ReadOnlySpan<byte> planes, Span<byte> records, int recordSize, int recordCount)
        {
            CheckLayout(planes.Length, records.Length, recordSize, recordCount);
            int wordsPerRecord = recordSize / sizeof(ulong);
            Span<ulong> sums = wordsPerRecord <= 64 ? stackalloc ulong[wordsPerRecord] : new ulong[wordsPerRecord];
            sums.Clear();
            int recordsInGroupsOf8 = BitConverter.IsLittleEndian ? recordCount & ~7 : 0;
            ref byte source = ref MemoryMarshal.GetReference(planes);
            ref byte target = ref MemoryMarshal.GetReference(records);
            for(int r0 = 0; r0 < recordsInGroupsOf8; r0 += 8)
            {
                for(int w = 0; w < wordsPerRecord; ++w)
                {
                    int planeOffset = (w * sizeof(ulong) * recordCount) + r0;
                    ulong x0 = Load(ref source, planeOffset);
                    ulong x1 = Load(ref source, planeOffset + recordCount);
                    ulong x2 = Load(ref source, planeOffset + (2 * recordCount));
                    ulong x3 = Load(ref source, planeOffset + (3 * recordCount));
                    ulong x4 = Load(ref source, planeOffset + (4 * recordCount));
                    ulong x5 = Load(ref source, planeOffset + (5 * recordCount));
                    ulong x6 = Load(ref source, planeOffset + (6 * recordCount));
                    ulong x7 = Load(ref source, planeOffset + (7 * recordCount));
                    Transpose(ref x0, ref x1, ref x2, ref x3, ref x4, ref x5, ref x6, ref x7);
                    int recordWordOffset = (r0 * recordSize) + (w * sizeof(ulong));
                    ulong sum = sums[w];
                    sum += x0;
                    Store(ref target, recordWordOffset, sum);
                    sum += x1;
                    Store(ref target, recordWordOffset + recordSize, sum);
                    sum += x2;
                    Store(ref target, recordWordOffset + (2 * recordSize), sum);
                    sum += x3;
                    Store(ref target, recordWordOffset + (3 * recordSize), sum);
                    sum += x4;
                    Store(ref target, recordWordOffset + (4 * recordSize), sum);
                    sum += x5;
                    Store(ref target, recordWordOffset + (5 * recordSize), sum);
                    sum += x6;
                    Store(ref target, recordWordOffset + (6 * recordSize), sum);
                    sum += x7;
                    Store(ref target, recordWordOffset + (7 * recordSize), sum);
                    sums[w] = sum;
                }
            }

            for(int r = recordsInGroupsOf8; r < recordCount; ++r)
            {
                for(int w = 0; w < wordsPerRecord; ++w)
                {
                    ulong difference = 0;
                    for(int k = 0; k < sizeof(ulong); ++k)
                    {
                        difference |= (ulong)planes[(((w * sizeof(ulong)) + k) * recordCount) + r] << (8 * k);
                    }

                    sums[w] += difference;
                    BinaryPrimitives.WriteUInt64LittleEndian(records[((r * recordSize) + (w * sizeof(ulong)))..], sums[w]);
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
        /// Checks that records and planes are each exactly <paramref name="recordCount"/> records of <paramref name="recordSize"/> bytes, a
        /// whole number of 8-byte words, or no records of size 0 for a day cached as empty, before the unchecked loads and stores of
        /// <see cref="DeltaEncodeAndShuffle"/> and <see cref="UnshuffleAndDeltaDecode"/> touch them
        /// </summary>
        private static void CheckLayout(int fromLength, int toLength, int recordSize, int recordCount)
        {
            if(recordSize < 0 || recordSize % sizeof(ulong) != 0 || (recordSize == 0 && recordCount != 0) || recordCount < 0 || (long)recordSize * recordCount != fromLength || fromLength != toLength)
            {
                throw new ArgumentException(Invariant($"{recordCount} records of {recordSize} bytes do not fit {fromLength} and {toLength} bytes."));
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
        /// Decompresses a zstd frame into a buffer as large as zstd's bound on its decompressed size (the size its header states, when it
        /// states one), or as a stream when that bound cannot be read or passes <see cref="MaxDecompressedSizeBound"/>. zstd itself fails a
        /// frame that holds more than the bound, or other than a size it states.
        /// </summary>
        /// <param name="frame">The zstd frame</param>
        /// <param name="allowPooledBuffer">Whether the bytes may go into a buffer rented from the shared pool, rather than an array of exactly
        /// their length</param>
        /// <param name="decompressedLength">How many bytes of the returned buffer hold the decompressed bytes</param>
        /// <param name="decompressedBufferRented">Whether the returned buffer was rented from the shared pool, for the caller to return</param>
        /// <exception cref="InvalidDataException">The bytes are no zstd</exception>
        private static byte[] DecompressZstdFrame(ReadOnlySpan<byte> frame, bool allowPooledBuffer, out int decompressedLength, out bool decompressedBufferRented)
        {
            Decompressor decompressor = Decompressors.Rent();
            byte[] decompressedBuffer = null;
            decompressedBufferRented = false;
            try
            {
                ulong decompressedSizeBound = GetDecompressedSizeBound(frame);
                if(decompressedSizeBound > 0 && decompressedSizeBound <= MaxDecompressedSizeBound)
                {
                    int capacity = (int)decompressedSizeBound;
                    decompressedBufferRented = allowPooledBuffer && capacity <= MaxPooledBufferSize;
                    decompressedBuffer = decompressedBufferRented ? ArrayPool<byte>.Shared.Rent(capacity) : GC.AllocateUninitializedArray<byte>(capacity);
                    decompressedLength = decompressor.Unwrap(frame, decompressedBuffer.AsSpan(0, capacity));
                    if(!allowPooledBuffer && decompressedLength != capacity)
                    {
                        decompressedBuffer = decompressedBuffer.AsSpan(0, decompressedLength).ToArray();
                    }
                }
                else
                {
                    using MemoryStream frameStream = new(frame.ToArray(), writable: false);
                    using DecompressionStream decompressionStream = new(frameStream, decompressor, 65536, checkEndOfStream: true, preserveDecompressor: true, leaveOpen: true);
                    using MemoryStream decompressedStream = new();
                    decompressionStream.CopyTo(decompressedStream);
                    decompressedLength = (int)decompressedStream.Length;
                    decompressedBuffer = decompressedStream.ToArray();
                }

                Decompressors.Return(decompressor);
                return decompressedBuffer;
            }
            catch(Exception ex)
            {
                // never given back: a decompressor a stream failed on fails the next stream too
                decompressor.Dispose();
                if(decompressedBufferRented)
                {
                    ArrayPool<byte>.Shared.Return(decompressedBuffer);
                    decompressedBufferRented = false;
                }

                if(ex is ZstdException || ex is EndOfStreamException)
                {
                    throw new InvalidDataException(Invariant($"A block is no zstd: {ex.Message}"), ex);
                }

                throw;
            }
        }

        /// <summary>
        /// Gets zstd's bound on a frame's decompressed size: the size its header states when it states one, else an upper bound from its
        /// blocks; 0 when its header cannot be read
        /// </summary>
        private static ulong GetDecompressedSizeBound(ReadOnlySpan<byte> frame)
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
