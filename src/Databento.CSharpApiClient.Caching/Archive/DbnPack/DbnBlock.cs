using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using Databento.CSharpApiClient.Caching.Cache;

using ZstdSharp;

namespace Databento.CSharpApiClient.Caching.Archive.DbnPack
{
    /// <summary>
    /// How a DbnPack file's block stores its bytes; the block's first byte names it, so every block decodes on its own
    /// </summary>
    internal enum DbnBlockEncoding : byte
    {
        /// <summary>
        /// The bytes zstd-compressed as they are: a day file's DBN, a day's DBN header, or records not all of one size of 8-byte words.
        /// </summary>
        Zstd = 0,

        /// <summary>
        /// A whole DBN: the header as it is, then each record replaced by its difference from the previous one, 8 bytes at a time, the records then stored byte by byte
        /// (all their first bytes, then all their second bytes, and so on), all of it zstd-compressed. Written in <c>DBNPK01</c> files.
        /// </summary>
        DeltaShuffleZstd = 1,

        /// <summary>
        /// Records alone, all of one size: the record size and each 8-byte word's <see cref="DbnWordTransform"/>, then the words transformed and stored byte by byte, zstd-compressed.
        /// Written in <c>DBNPK02</c> files.
        /// </summary>
        WordTransformShuffleZstd = 2,
    }

    /// <summary>
    /// What an encoding-2 block does to one 8-byte word of each record before the shuffle
    /// </summary>
    internal enum DbnWordTransform : byte
    {
        /// <summary>
        /// The word as it is: for sizes, flags and ids, which repeat or jump rather than drift, so their differences compress worse than they do.
        /// </summary>
        None = 0,

        /// <summary>
        /// The word minus the same word of the record before, wrapping: for timestamps, which mostly move forward. A timestamp that can step back, as a trade's <c>ts_event</c> does,
        /// takes <see cref="ZigzagDelta"/>.
        /// </summary>
        Delta = 1,

        /// <summary>
        /// That difference read as signed and zigzagged, <c>(d &lt;&lt; 1) ^ (d &gt;&gt; 63)</c>: for prices, whose falls then leave the high bytes zero.
        /// </summary>
        ZigzagDelta = 2,
    }

    /// <summary>
    /// Encodes DBN into a DbnPack file's block and back. Within a day file (one symbol's records of one UTC day, as the cache saves them) of one schema every record has the same size,
    /// and most of its fields are constant or step evenly from one record to the next, so transformed word by word and stored byte by byte they come out as long runs zstd stores in a few bytes.
    /// The encodings work on 8-byte words and know no field's meaning; a schema's table of transforms comes from outside. They give back the exact bytes.
    /// <para>Terms: a block is a first byte naming its encoding, a head (encoding 2's record size and transform codes), then one zstd frame. To shuffle records is to store them byte by byte:
    /// byte <c>j</c> of record <c>i</c> goes to position <c>j * count + i</c>, so plane <c>j</c> holds byte <c>j</c> of every record.</para>
    /// </summary>
    internal static class DbnBlock
    {
        /// <summary>
        /// The zstd level blocks are written at unless a compaction names another, the level the cache writes day files at
        /// </summary>
        public const int CompressionLevel = 3;

        /// <summary>
        /// The lowest zstd level a block may be written at
        /// </summary>
        public const int MinCompressionLevel = 1;

        /// <summary>
        /// The highest zstd level a block may be written at: zstd's levels above it, which its own tool takes only with <c>--ultra</c>, take hundreds of MB a compressor on a whole-day block
        /// of a large schema, and a level's compressors stay pooled while the process runs
        /// </summary>
        public const int MaxCompressionLevel = 19;

        /// <summary>
        /// Bytes of a DBN file before its metadata: "DBN", the version, and the metadata's length
        /// </summary>
        private const int PreludeLength = 8;

        /// <summary>
        /// How many words' transform codes fit in one byte of an encoding-2 block's head: each word's transform is written as a 2-bit code (0 none, 1 delta, 2 zigzag delta; 3 is refused),
        /// so one byte holds the codes of 4 words
        /// </summary>
        private const int TransformCodesPerByte = 4;

        /// <summary>
        /// The largest decompressed size, stated or bounded by a frame's header, decompressed straight into a buffer of that size. A frame of a larger one is decompressed as a stream,
        /// so a corrupt size cannot ask for an outsized buffer.
        /// </summary>
        private const int MaxDecompressedSizeBound = 1 << 30;

        /// <summary>
        /// The largest buffer rented from the shared pool; a larger one is allocated, so the pool does not keep it
        /// </summary>
        private const int MaxPooledBufferSize = 16 << 20;

        /// <summary>
        /// Compressors by zstd level, each taken by an encode and given back after it, since one serves one call at a time; a level's pool is made when a block is first written at it,
        /// and keeps at most one per processor, however many calls ran at once
        /// </summary>
        private static readonly ConcurrentDictionary<int, ZstdContextPool<Compressor>> CompressorsByLevel = new();

        /// <summary>
        /// Decompressors, pooled as <see cref="CompressorsByLevel"/>'s are; a frame decodes the same whatever level it was written at
        /// </summary>
        private static readonly ZstdContextPool<Decompressor> Decompressors = new(() => new Decompressor(), Environment.ProcessorCount);

        /// <summary>
        /// Encodes a whole DBN into a block of a <c>DBNPK01</c> file: encoding 1, delta-encoded and shuffled, when its records are all of one size of 8-byte words, as they are within a schema,
        /// else encoding 0, compressed as it is
        /// </summary>
        /// <param name="dbnBytes">The DBN bytes, uncompressed, header and records</param>
        /// <returns>The block, its first byte naming its encoding</returns>
        /// <exception cref="InvalidDataException">The bytes are no DBN</exception>
        public static byte[] FromDbn(byte[] dbnBytes)
        {
            ArgumentNullException.ThrowIfNull(dbnBytes);
            bool isShuffled = TryFindRecords(dbnBytes, out int recordsOffset, out int recordSize, out int recordCount);
            if(!isShuffled)
            {
                return CompressBlock(DbnBlockEncoding.Zstd, ReadOnlySpan<byte>.Empty, dbnBytes, CompressionLevel);
            }

            byte[] rentedArrangedBuffer = ArrayPool<byte>.Shared.Rent(dbnBytes.Length);
            try
            {
                dbnBytes.AsSpan(0, recordsOffset).CopyTo(rentedArrangedBuffer);
                DeltaEncodeAndShuffle(dbnBytes.AsSpan(recordsOffset), rentedArrangedBuffer.AsSpan(recordsOffset, dbnBytes.Length - recordsOffset), recordSize, recordCount);
                return CompressBlock(DbnBlockEncoding.DeltaShuffleZstd, ReadOnlySpan<byte>.Empty, rentedArrangedBuffer.AsSpan(0, dbnBytes.Length), CompressionLevel);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rentedArrangedBuffer);
            }
        }

        /// <summary>
        /// Encodes bytes into an encoding-0 block, zstd-compressed as they are: a day's DBN header, as a <c>DBNPK02</c> file keeps it
        /// </summary>
        /// <param name="dbnBytes">The bytes</param>
        /// <param name="compressionLevel">The zstd level, from <see cref="MinCompressionLevel"/> to <see cref="MaxCompressionLevel"/></param>
        /// <returns>The block, its first byte naming its encoding</returns>
        /// <exception cref="ArgumentOutOfRangeException">The level is out of that range</exception>
        public static byte[] FromBytesAsTheyAre(ReadOnlySpan<byte> dbnBytes, int compressionLevel = CompressionLevel)
        {
            return CompressBlock(DbnBlockEncoding.Zstd, ReadOnlySpan<byte>.Empty, dbnBytes, compressionLevel);
        }

        /// <summary>
        /// Encodes records into a block in the encoding chosen, by default encoding 2 where possible. Encoding 2 is possible when the records are all of one size, a whole number of 8-byte words,
        /// as a schema's are: each word is transformed as <paramref name="wordTransforms"/> says, or by zigzag delta when it does not hold one transform for each word of the record.
        /// Encoding 0, the records compressed as they are, is always possible, and smaller for a record or a few; under <see cref="DbnBlockEncodingChoice.Smallest"/> no block is larger than
        /// plain zstd, whatever the data.
        /// </summary>
        /// <param name="recordBytes">The records, as DBN holds them after its header, each starting with its length in 4-byte units</param>
        /// <param name="wordTransforms">The transform of each 8-byte word of a record, the schema's</param>
        /// <param name="compressionLevel">The zstd level, from <see cref="MinCompressionLevel"/> to <see cref="MaxCompressionLevel"/></param>
        /// <param name="encodingChoice">Encoding 2 where possible, the default, encoding 0, or the smaller of the two</param>
        /// <returns>The block, its first byte naming its encoding</returns>
        /// <exception cref="InvalidDataException">A record's length runs past the bytes</exception>
        /// <exception cref="ArgumentOutOfRangeException">The level is out of that range, or the choice is no <see cref="DbnBlockEncodingChoice"/></exception>
        public static byte[] FromRecords(
            ReadOnlySpan<byte> recordBytes,
            ReadOnlySpan<DbnWordTransform> wordTransforms,
            int compressionLevel = CompressionLevel,
            DbnBlockEncodingChoice encodingChoice = DbnBlockEncodingChoice.WordTransformShuffleZstd)
        {
            if(!Enum.IsDefined(encodingChoice))
            {
                throw new ArgumentOutOfRangeException(nameof(encodingChoice), encodingChoice, "No such encoding choice.");
            }

            // read first under every choice, so a record running past the bytes throws whichever encoding is written
            bool oneSize = TryFindRecordSize(recordBytes, out int recordSize);
            if(encodingChoice == DbnBlockEncodingChoice.ZstdOnly || !oneSize)
            {
                return CompressBlock(DbnBlockEncoding.Zstd, ReadOnlySpan<byte>.Empty, recordBytes, compressionLevel);
            }

            byte[] transformedBlock = EncodeWordTransformed(recordBytes, recordSize, wordTransforms, compressionLevel);
            if(encodingChoice == DbnBlockEncodingChoice.WordTransformShuffleZstd)
            {
                return transformedBlock;
            }

            byte[] plainBlock = CompressBlock(DbnBlockEncoding.Zstd, ReadOnlySpan<byte>.Empty, recordBytes, compressionLevel);
            return plainBlock.Length < transformedBlock.Length ? plainBlock : transformedBlock;
        }

        /// <summary>
        /// Encodes records of one size of 8-byte words into a block of encoding 2, even where encoding 0 would be smaller, so tests can check encoding 2 itself
        /// </summary>
        /// <param name="recordBytes">The records, at least one, all of one size, a whole number of 8-byte words</param>
        /// <param name="wordTransforms">The transform of each 8-byte word of a record, or zigzag delta on every word when it does not hold one transform for each word of the record</param>
        /// <returns>The block of encoding 2</returns>
        /// <exception cref="ArgumentException">The records are not all of one such size</exception>
        internal static byte[] EncodeWordTransformed(ReadOnlySpan<byte> recordBytes, ReadOnlySpan<DbnWordTransform> wordTransforms)
        {
            if(!TryFindRecordSize(recordBytes, out int recordSize))
            {
                throw new ArgumentException(Invariant($"{recordBytes.Length} bytes are no records of one size of 8-byte words."), nameof(recordBytes));
            }

            return EncodeWordTransformed(recordBytes, recordSize, wordTransforms, CompressionLevel);
        }

        private static byte[] EncodeWordTransformed(ReadOnlySpan<byte> recordBytes, int recordSize, ReadOnlySpan<DbnWordTransform> wordTransforms, int compressionLevel)
        {
            int wordsPerRecord = recordSize / sizeof(ulong);
            int recordCount = recordBytes.Length / recordSize;
            Span<DbnWordTransform> transforms = wordsPerRecord <= 64 ? stackalloc DbnWordTransform[wordsPerRecord] : new DbnWordTransform[wordsPerRecord];
            if(wordTransforms.Length == wordsPerRecord)
            {
                wordTransforms.CopyTo(transforms);
            }
            else
            {
                transforms.Fill(DbnWordTransform.ZigzagDelta);
            }

            Span<byte> prefix = stackalloc byte[1 + GetTransformByteCount(wordsPerRecord)];
            prefix.Clear();
            prefix[0] = recordBytes[0];
            for(int w = 0; w < wordsPerRecord; ++w)
            {
                if(!Enum.IsDefined(transforms[w]))
                {
                    throw new ArgumentException(Invariant($"Word {w} has transform {(byte)transforms[w]}, which no block has."), nameof(wordTransforms));
                }

                prefix[1 + (w / TransformCodesPerByte)] |= (byte)((byte)transforms[w] << (2 * (w % TransformCodesPerByte)));
            }

            byte[] rentedPlanesBuffer = ArrayPool<byte>.Shared.Rent(recordBytes.Length);
            try
            {
                Span<byte> planes = rentedPlanesBuffer.AsSpan(0, recordBytes.Length);
                TransformAndShuffle(recordBytes, planes, recordSize, recordCount, transforms);
                return CompressBlock(DbnBlockEncoding.WordTransformShuffleZstd, prefix, planes, compressionLevel);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rentedPlanesBuffer);
            }
        }

        /// <summary>
        /// Decodes a block back into the bytes it was made from, uncompressed
        /// </summary>
        /// <returns>The bytes: a whole DBN for encoding 1, records for encoding 2, whatever was compressed for encoding 0</returns>
        /// <exception cref="InvalidDataException">The block is of an encoding this build does not know, or does not decode</exception>
        public static byte[] Decode(ReadOnlySpan<byte> block)
        {
            return Decode(block, ReadOnlySpan<byte>.Empty, rentBuffer: false, out _, out _);
        }

        /// <summary>
        /// Decodes a block after bytes given, into a buffer rented from the shared pool up to <see cref="MaxPooledBufferSize"/>, so a read of a day's block whose zstd frame states its size,
        /// as every block this library writes does, takes no fresh memory the size of the day: decoded into an array of its own, a block of 85,000 bytes or more would go on the large-object heap,
        /// which only a full collection frees.
        /// </summary>
        /// <param name="block">The block</param>
        /// <param name="prefix">The bytes to put before the decoded ones, such as a day's DBN header before its records</param>
        /// <param name="length">How many bytes of the returned buffer hold the prefix and the decoded bytes</param>
        /// <param name="rented">Whether the returned buffer was rented, for the caller to return to the shared pool once done with it</param>
        /// <returns>The buffer: the prefix, then the bytes <see cref="Decode(ReadOnlySpan{byte})"/> returns</returns>
        /// <exception cref="InvalidDataException">The block is of an encoding this build does not know, or does not decode</exception>
        internal static byte[] DecodeAfter(ReadOnlySpan<byte> block, ReadOnlySpan<byte> prefix, out int length, out bool rented)
        {
            return Decode(block, prefix, rentBuffer: true, out length, out rented);
        }

        /// <summary>
        /// Delta-encodes and shuffles records, as encoding 1 does: <see cref="TransformAndShuffle"/> with every word delta-encoded
        /// </summary>
        internal static void DeltaEncodeAndShuffle(ReadOnlySpan<byte> records, Span<byte> planes, int recordSize, int recordCount)
        {
            CheckLayout(records.Length, planes.Length, recordSize, recordCount);
            Span<DbnWordTransform> transforms = recordSize <= 512 ? stackalloc DbnWordTransform[recordSize / sizeof(ulong)] : new DbnWordTransform[recordSize / sizeof(ulong)];
            transforms.Fill(DbnWordTransform.Delta);
            TransformAndShuffle(records, planes, recordSize, recordCount, transforms);
        }

        /// <summary>
        /// Undoes <see cref="DeltaEncodeAndShuffle"/>
        /// </summary>
        internal static void UnshuffleAndDeltaDecode(ReadOnlySpan<byte> planes, Span<byte> records, int recordSize, int recordCount)
        {
            CheckLayout(planes.Length, records.Length, recordSize, recordCount);
            Span<DbnWordTransform> transforms = recordSize <= 512 ? stackalloc DbnWordTransform[recordSize / sizeof(ulong)] : new DbnWordTransform[recordSize / sizeof(ulong)];
            transforms.Fill(DbnWordTransform.Delta);
            UnshuffleAndUntransform(planes, records, recordSize, recordCount, transforms);
        }

        /// <summary>
        /// Transforms and shuffles records: each 8-byte word as its transform says, then byte b of record r goes to plane b, at r.
        /// Eight records are taken at once, each 8-byte word of them transposed as an 8 by 8 byte matrix, so a plane gets 8 bytes in one write; the last records, fewer than 8, go a byte at a time.
        /// </summary>
        /// <param name="records">The records, <paramref name="recordCount"/> of <paramref name="recordSize"/> bytes</param>
        /// <param name="planes">Where the planes go, as many bytes as the records</param>
        /// <param name="recordSize">Bytes of each record, a whole number of 8-byte words</param>
        /// <param name="recordCount">How many records there are</param>
        /// <param name="wordTransforms">The transform of each word of a record</param>
        internal static void TransformAndShuffle(ReadOnlySpan<byte> records, Span<byte> planes, int recordSize, int recordCount, ReadOnlySpan<DbnWordTransform> wordTransforms)
        {
            CheckLayout(records.Length, planes.Length, recordSize, recordCount);
            int wordsPerRecord = recordSize / sizeof(ulong);
            CheckTransforms(wordTransforms, wordsPerRecord);
            int recordsInGroupsOf8 = BitConverter.IsLittleEndian ? recordCount & ~7 : 0;
            ref byte source = ref MemoryMarshal.GetReference(records);
            ref byte target = ref MemoryMarshal.GetReference(planes);
            for(int r0 = 0; r0 < recordsInGroupsOf8; r0 += 8)
            {
                for(int w = 0; w < wordsPerRecord; ++w)
                {
                    // the previous word counts for a delta alone, and the zigzag runs on a zigzag delta alone
                    ulong previousMask = wordTransforms[w] == DbnWordTransform.None ? 0 : ulong.MaxValue;
                    bool isZigzag = wordTransforms[w] == DbnWordTransform.ZigzagDelta;
                    int recordWordOffset = (r0 * recordSize) + (w * sizeof(ulong));
                    ulong previous = r0 == 0 ? 0 : Load(ref source, recordWordOffset - recordSize) & previousMask;
                    ulong x0 = Load(ref source, recordWordOffset);
                    ulong x1 = Load(ref source, recordWordOffset + recordSize);
                    ulong x2 = Load(ref source, recordWordOffset + (2 * recordSize));
                    ulong x3 = Load(ref source, recordWordOffset + (3 * recordSize));
                    ulong x4 = Load(ref source, recordWordOffset + (4 * recordSize));
                    ulong x5 = Load(ref source, recordWordOffset + (5 * recordSize));
                    ulong x6 = Load(ref source, recordWordOffset + (6 * recordSize));
                    ulong x7 = Load(ref source, recordWordOffset + (7 * recordSize));
                    ulong d0 = x0 - previous;
                    ulong d1 = x1 - (x0 & previousMask);
                    ulong d2 = x2 - (x1 & previousMask);
                    ulong d3 = x3 - (x2 & previousMask);
                    ulong d4 = x4 - (x3 & previousMask);
                    ulong d5 = x5 - (x4 & previousMask);
                    ulong d6 = x6 - (x5 & previousMask);
                    ulong d7 = x7 - (x6 & previousMask);
                    if(isZigzag)
                    {
                        d0 = Zigzag(d0);
                        d1 = Zigzag(d1);
                        d2 = Zigzag(d2);
                        d3 = Zigzag(d3);
                        d4 = Zigzag(d4);
                        d5 = Zigzag(d5);
                        d6 = Zigzag(d6);
                        d7 = Zigzag(d7);
                    }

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
                    ulong previous = r == 0 || wordTransforms[w] == DbnWordTransform.None ? 0 : BinaryPrimitives.ReadUInt64LittleEndian(records[(recordWordOffset - recordSize)..]);
                    ulong difference = BinaryPrimitives.ReadUInt64LittleEndian(records[recordWordOffset..]) - previous;
                    if(wordTransforms[w] == DbnWordTransform.ZigzagDelta)
                    {
                        difference = Zigzag(difference);
                    }

                    for(int k = 0; k < sizeof(ulong); ++k)
                    {
                        planes[(((w * sizeof(ulong)) + k) * recordCount) + r] = (byte)(difference >> (8 * k));
                    }
                }
            }
        }

        /// <summary>
        /// Undoes <see cref="TransformAndShuffle"/>: unshuffles 8 records by 8 bytes at a time, undoing each word's transform as it goes; the last records, fewer than 8, go a byte at a time
        /// </summary>
        /// <param name="planes">The planes, as many bytes as the records</param>
        /// <param name="records">Where the records go, <paramref name="recordCount"/> of <paramref name="recordSize"/> bytes</param>
        /// <param name="recordSize">Bytes of each record, a whole number of 8-byte words</param>
        /// <param name="recordCount">How many records there are</param>
        /// <param name="wordTransforms">The transform of each word of a record</param>
        internal static void UnshuffleAndUntransform(ReadOnlySpan<byte> planes, Span<byte> records, int recordSize, int recordCount, ReadOnlySpan<DbnWordTransform> wordTransforms)
        {
            CheckLayout(planes.Length, records.Length, recordSize, recordCount);
            int wordsPerRecord = recordSize / sizeof(ulong);
            CheckTransforms(wordTransforms, wordsPerRecord);
            Span<ulong> sums = wordsPerRecord <= 64 ? stackalloc ulong[wordsPerRecord] : new ulong[wordsPerRecord];
            sums.Clear();
            int recordsInGroupsOf8 = BitConverter.IsLittleEndian ? recordCount & ~7 : 0;
            ref byte source = ref MemoryMarshal.GetReference(planes);
            ref byte target = ref MemoryMarshal.GetReference(records);
            for(int r0 = 0; r0 < recordsInGroupsOf8; r0 += 8)
            {
                for(int w = 0; w < wordsPerRecord; ++w)
                {
                    ulong previousMask = wordTransforms[w] == DbnWordTransform.None ? 0 : ulong.MaxValue;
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
                    if(wordTransforms[w] == DbnWordTransform.ZigzagDelta)
                    {
                        x0 = Unzigzag(x0);
                        x1 = Unzigzag(x1);
                        x2 = Unzigzag(x2);
                        x3 = Unzigzag(x3);
                        x4 = Unzigzag(x4);
                        x5 = Unzigzag(x5);
                        x6 = Unzigzag(x6);
                        x7 = Unzigzag(x7);
                    }

                    int recordWordOffset = (r0 * recordSize) + (w * sizeof(ulong));
                    ulong sum = sums[w];
                    sum = (sum & previousMask) + x0;
                    Store(ref target, recordWordOffset, sum);
                    sum = (sum & previousMask) + x1;
                    Store(ref target, recordWordOffset + recordSize, sum);
                    sum = (sum & previousMask) + x2;
                    Store(ref target, recordWordOffset + (2 * recordSize), sum);
                    sum = (sum & previousMask) + x3;
                    Store(ref target, recordWordOffset + (3 * recordSize), sum);
                    sum = (sum & previousMask) + x4;
                    Store(ref target, recordWordOffset + (4 * recordSize), sum);
                    sum = (sum & previousMask) + x5;
                    Store(ref target, recordWordOffset + (5 * recordSize), sum);
                    sum = (sum & previousMask) + x6;
                    Store(ref target, recordWordOffset + (6 * recordSize), sum);
                    sum = (sum & previousMask) + x7;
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

                    if(wordTransforms[w] == DbnWordTransform.ZigzagDelta)
                    {
                        difference = Unzigzag(difference);
                    }

                    sums[w] = (wordTransforms[w] == DbnWordTransform.None ? 0 : sums[w]) + difference;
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
        /// Zigzags a difference read as signed: 0, -1, 1, -2 become 0, 1, 2, 3
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ulong Zigzag(ulong difference)
        {
            return (difference << 1) ^ (ulong)((long)difference >> 63);
        }

        /// <summary>
        /// Undoes <see cref="Zigzag"/>
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ulong Unzigzag(ulong zigzagged)
        {
            return (zigzagged >> 1) ^ (0UL - (zigzagged & 1));
        }

        /// <summary>
        /// Decodes a block after a prefix, into an array of exactly their length, or with <paramref name="rentBuffer"/> a buffer rented from the shared pool when they fit one
        /// </summary>
        private static byte[] Decode(ReadOnlySpan<byte> block, ReadOnlySpan<byte> prefix, bool rentBuffer, out int length, out bool rented)
        {
            if(block.IsEmpty)
            {
                throw new InvalidDataException("A block is empty.");
            }

            switch((DbnBlockEncoding)block[0])
            {
                case DbnBlockEncoding.Zstd:
                    return prefix.IsEmpty && !rentBuffer
                        ? DecompressZstdFrame(block[1..], allowPooledBuffer: false, out length, out rented)
                        : DecodeZstd(block[1..], prefix, rentBuffer, out length, out rented);
                case DbnBlockEncoding.DeltaShuffleZstd:
                    return DecodeDeltaShuffled(block[1..], prefix, rentBuffer, out length, out rented);
                case DbnBlockEncoding.WordTransformShuffleZstd:
                    return DecodeWordTransformed(block[1..], prefix, rentBuffer, out length, out rented);
                default:
                    throw new InvalidDataException(Invariant($"A block is of encoding {block[0]}, which this build does not know."));
            }
        }

        /// <summary>
        /// Gets a buffer for a prefix and the bytes a block decodes to, the prefix copied in: rented from the shared pool when <paramref name="rentBuffer"/> and they fit one,
        /// else an array of exactly their length
        /// </summary>
        private static byte[] CreateOutput(ReadOnlySpan<byte> prefix, int decodedLength, bool rentBuffer, out int length, out bool rented)
        {
            length = prefix.Length + decodedLength;
            rented = rentBuffer && length <= MaxPooledBufferSize;
            byte[] output = rented ? ArrayPool<byte>.Shared.Rent(length) : GC.AllocateUninitializedArray<byte>(length);
            prefix.CopyTo(output);
            return output;
        }

        /// <summary>
        /// Decodes what follows an encoding-0 block's first byte after a prefix: one zstd frame of the bytes as they are
        /// </summary>
        private static byte[] DecodeZstd(ReadOnlySpan<byte> frameBytes, ReadOnlySpan<byte> prefix, bool rentBuffer, out int length, out bool rented)
        {
            byte[] decompressedBuffer = DecompressZstdFrame(frameBytes, allowPooledBuffer: true, out int decompressedLength, out bool decompressedBufferRented);
            try
            {
                byte[] output = CreateOutput(prefix, decompressedLength, rentBuffer, out length, out rented);
                decompressedBuffer.AsSpan(0, decompressedLength).CopyTo(output.AsSpan(prefix.Length));
                return output;
            }
            finally
            {
                if(decompressedBufferRented)
                {
                    ArrayPool<byte>.Shared.Return(decompressedBuffer);
                }
            }
        }

        /// <summary>
        /// Decodes what follows an encoding-1 block's first byte after a prefix: one zstd frame of a whole DBN, its records delta-encoded and shuffled
        /// </summary>
        private static byte[] DecodeDeltaShuffled(ReadOnlySpan<byte> frameBytes, ReadOnlySpan<byte> prefix, bool rentBuffer, out int length, out bool rented)
        {
            byte[] arrangedBuffer = DecompressZstdFrame(frameBytes, allowPooledBuffer: true, out int arrangedLength, out bool arrangedBufferRented);
            try
            {
                ReadOnlySpan<byte> arrangedBytes = arrangedBuffer.AsSpan(0, arrangedLength);
                if(!TryFindRecords(arrangedBytes, out int recordsOffset, out int recordSize, out int recordCount, isShuffled: true))
                {
                    throw new InvalidDataException(Invariant($"A shuffled block's {arrangedLength} bytes hold no records of one size."));
                }

                byte[] output = CreateOutput(prefix, arrangedLength, rentBuffer, out length, out rented);
                Span<byte> dbnBytes = output.AsSpan(prefix.Length, arrangedLength);
                arrangedBytes[..recordsOffset].CopyTo(dbnBytes);
                UnshuffleAndDeltaDecode(arrangedBytes[recordsOffset..], dbnBytes[recordsOffset..], recordSize, recordCount);
                return output;
            }
            finally
            {
                if(arrangedBufferRented)
                {
                    ArrayPool<byte>.Shared.Return(arrangedBuffer);
                }
            }
        }

        /// <summary>
        /// Decodes what follows an encoding-2 block's first byte after a prefix: the record size (one byte, in 4-byte units), the words' transform codes, then the zstd frame of the planes
        /// </summary>
        private static byte[] DecodeWordTransformed(ReadOnlySpan<byte> body, ReadOnlySpan<byte> prefix, bool rentBuffer, out int length, out bool rented)
        {
            if(body.IsEmpty)
            {
                throw new InvalidDataException("A block of encoding 2 holds no record size.");
            }

            int recordSize = body[0] * 4;
            if(recordSize == 0 || recordSize % sizeof(ulong) != 0)
            {
                throw new InvalidDataException(Invariant($"A block of encoding 2 holds records of {recordSize} bytes, not a whole number of 8-byte words."));
            }

            int wordsPerRecord = recordSize / sizeof(ulong);
            int transformByteCount = GetTransformByteCount(wordsPerRecord);
            if(body.Length < 1 + transformByteCount)
            {
                throw new InvalidDataException(Invariant($"A block of encoding 2 ends before the transforms of its {wordsPerRecord} words."));
            }

            Span<DbnWordTransform> transforms = wordsPerRecord <= 64 ? stackalloc DbnWordTransform[wordsPerRecord] : new DbnWordTransform[wordsPerRecord];
            for(int code = 0; code < transformByteCount * TransformCodesPerByte; ++code)
            {
                int transform = (body[1 + (code / TransformCodesPerByte)] >> (2 * (code % TransformCodesPerByte))) & 3;
                if(code >= wordsPerRecord ? transform != 0 : !Enum.IsDefined((DbnWordTransform)transform))
                {
                    throw new InvalidDataException(Invariant($"A block of encoding 2 names transform {transform} for word {code} of {wordsPerRecord}."));
                }

                if(code < wordsPerRecord)
                {
                    transforms[code] = (DbnWordTransform)transform;
                }
            }

            byte[] planesBuffer = DecompressZstdFrame(body[(1 + transformByteCount)..], allowPooledBuffer: true, out int planesLength, out bool planesBufferRented);
            try
            {
                if(planesLength % recordSize != 0)
                {
                    throw new InvalidDataException(Invariant($"A block of encoding 2 holds {planesLength} bytes, no whole number of {recordSize}-byte records."));
                }

                byte[] output = CreateOutput(prefix, planesLength, rentBuffer, out length, out rented);
                UnshuffleAndUntransform(planesBuffer.AsSpan(0, planesLength), output.AsSpan(prefix.Length, planesLength), recordSize, planesLength / recordSize, transforms);
                return output;
            }
            finally
            {
                if(planesBufferRented)
                {
                    ArrayPool<byte>.Shared.Return(planesBuffer);
                }
            }
        }

        /// <summary>
        /// Compresses bytes into one zstd frame after the block's encoding byte and the rest of its head: encoding 2's record size and transform codes, or nothing
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">The level is out of the range a block may be written at</exception>
        private static byte[] CompressBlock(DbnBlockEncoding encoding, ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> bytesToCompress, int compressionLevel)
        {
            ZstdContextPool<Compressor> compressors = GetCompressors(compressionLevel);
            Compressor compressor = compressors.Rent();
            try
            {
                int headLength = 1 + prefix.Length;
                byte[] blockBuffer = new byte[Compressor.GetCompressBound(bytesToCompress.Length) + headLength];
                blockBuffer[0] = (byte)encoding;
                prefix.CopyTo(blockBuffer.AsSpan(1));
                int compressedLength = compressor.Wrap(bytesToCompress, blockBuffer.AsSpan(headLength));
                byte[] block = blockBuffer.AsSpan(0, compressedLength + headLength).ToArray();
                compressors.Return(compressor);
                return block;
            }
            catch
            {
                compressor.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Gets the pool of compressors at a zstd level, made when a block is first written at it
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">The level is out of the range a block may be written at</exception>
        private static ZstdContextPool<Compressor> GetCompressors(int compressionLevel)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(compressionLevel, MinCompressionLevel);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(compressionLevel, MaxCompressionLevel);
            return CompressorsByLevel.GetOrAdd(compressionLevel, level => new ZstdContextPool<Compressor>(() => new Compressor(level), Environment.ProcessorCount));
        }

        /// <summary>
        /// Gets how many bytes name the transforms of a record's words, 2 bits each
        /// </summary>
        private static int GetTransformByteCount(int wordsPerRecord)
        {
            return (wordsPerRecord + TransformCodesPerByte - 1) / TransformCodesPerByte;
        }

        /// <summary>
        /// Finds the size of records that are all of one size, a whole number of 8-byte words, from each record's first byte, its length in 4-byte units. That byte caps any DBN record at 1,020 bytes,
        /// so one of whole 8-byte words is at most 1,016 bytes, and encoding 2's one-byte record size always holds it. The largest record today is a definition record, 520 bytes in DBN version 3.
        /// </summary>
        /// <returns><c>true</c> when there are records and they are all of one such size</returns>
        /// <exception cref="InvalidDataException">A record's length runs past the bytes</exception>
        private static bool TryFindRecordSize(ReadOnlySpan<byte> recordBytes, out int recordSize)
        {
            recordSize = recordBytes.IsEmpty ? 0 : recordBytes[0] * 4;
            bool isOneSize = recordSize > 0 && recordSize % sizeof(ulong) == 0 && recordBytes.Length % recordSize == 0;
            for(int at = 0; at < recordBytes.Length;)
            {
                int length = recordBytes[at] * 4;
                if(length == 0 || length > recordBytes.Length - at)
                {
                    throw new InvalidDataException(Invariant($"A record at byte {at} of {recordBytes.Length} is {length} bytes long."));
                }

                isOneSize &= length == recordSize;
                at += length;
            }

            return isOneSize;
        }

        /// <summary>
        /// Finds a DBN's records: where they start, the size of each and how many. They need to be all of one size, a whole number of 8-byte words, as a schema's records are.
        /// </summary>
        /// <param name="dbnBytes">The DBN bytes, uncompressed</param>
        /// <param name="recordsOffset">Where the records start, after the header</param>
        /// <param name="recordSize">Bytes of each record</param>
        /// <param name="recordCount">How many records there are</param>
        /// <param name="isShuffled">Whether the records are shuffled: the first record's length is then still the first byte of the records, but the other records' lengths are not where
        /// a record's would be</param>
        /// <returns><c>true</c> when the bytes are DBN of records of one size, or of none</returns>
        /// <exception cref="InvalidDataException">The bytes are no DBN</exception>
        private static bool TryFindRecords(ReadOnlySpan<byte> dbnBytes, out int recordsOffset, out int recordSize, out int recordCount, bool isShuffled = false)
        {
            recordsOffset = FindRecordsOffset(dbnBytes);
            recordSize = 0;
            recordCount = 0;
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
        /// Finds where a DBN's records start, after its header: "DBN", the version, the metadata's length and the metadata
        /// </summary>
        /// <exception cref="InvalidDataException">The bytes are no DBN</exception>
        internal static int FindRecordsOffset(ReadOnlySpan<byte> dbnBytes)
        {
            if(dbnBytes.Length < PreludeLength || dbnBytes[0] != (byte)'D' || dbnBytes[1] != (byte)'B' || dbnBytes[2] != (byte)'N')
            {
                throw new InvalidDataException("A day file's bytes are no DBN.");
            }

            uint metadataLength = BinaryPrimitives.ReadUInt32LittleEndian(dbnBytes[4..]);
            if(metadataLength > (uint)(dbnBytes.Length - PreludeLength))
            {
                throw new InvalidDataException(Invariant($"A DBN of {dbnBytes.Length} bytes claims {metadataLength} bytes of metadata."));
            }

            return PreludeLength + (int)metadataLength;
        }

        /// <summary>
        /// Checks that records and planes are each exactly <paramref name="recordCount"/> records of <paramref name="recordSize"/> bytes, a whole number of 8-byte words,
        /// or no records of size 0 for a day cached as empty (saved, holding no records), before the unchecked loads and stores of <see cref="TransformAndShuffle"/>
        /// and <see cref="UnshuffleAndUntransform"/> touch them
        /// </summary>
        private static void CheckLayout(int fromLength, int toLength, int recordSize, int recordCount)
        {
            if(recordSize < 0 || recordSize % sizeof(ulong) != 0 || (recordSize == 0 && recordCount != 0) || recordCount < 0 || (long)recordSize * recordCount != fromLength || fromLength != toLength)
            {
                throw new ArgumentException(Invariant($"{recordCount} records of {recordSize} bytes do not fit {fromLength} and {toLength} bytes."));
            }
        }

        private static void CheckTransforms(ReadOnlySpan<DbnWordTransform> wordTransforms, int wordsPerRecord)
        {
            if(wordTransforms.Length != wordsPerRecord)
            {
                throw new ArgumentException(Invariant($"{wordTransforms.Length} transforms do not fit records of {wordsPerRecord} words."), nameof(wordTransforms));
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
        /// Decompresses a zstd frame into a buffer as large as zstd's bound on its decompressed size (the size its header states, when it states one),
        /// or as a stream when that bound cannot be read or passes <see cref="MaxDecompressedSizeBound"/>. zstd itself fails a frame that holds more bytes than the bound,
        /// or a different number of bytes than the size it states.
        /// </summary>
        /// <param name="frame">The zstd frame</param>
        /// <param name="allowPooledBuffer">Whether the bytes may go into a buffer longer than they are, rented from the shared pool when they fit one, not an array of their length</param>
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
        /// Gets zstd's bound on a frame's decompressed size: the size its header states when it states one, else an upper bound from the frame's own zstd blocks (not DbnPack blocks);
        /// 0 when its header cannot be read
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
