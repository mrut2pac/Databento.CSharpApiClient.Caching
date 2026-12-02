using System;
using System.Buffers.Binary;

namespace Databento.CSharpApiClient.Caching.Cache
{
    /// <summary>
    /// Reads the header of a zstd frame (RFC 8878, section 3.1.1.1) for the content size it states. A frame compressed in one call states
    /// it; one written through a stream does not, and zstd's own <c>Decompressor.GetDecompressedSize</c> then gives a bound, not the size.
    /// </summary>
    internal static class ZstdFrame
    {
        private const uint Magic = 0xFD2FB528;

        private const int ReservedBit = 0x08;

        private const int SingleSegmentBit = 0x20;

        /// <summary>
        /// Gets the content size a zstd frame's header states
        /// </summary>
        /// <param name="frame">The frame, or at least its header</param>
        /// <returns>The size, or <c>null</c> when the header states none, or the bytes start no zstd frame whose header can be read</returns>
        public static ulong? StatedContentSize(ReadOnlySpan<byte> frame)
        {
            if(frame.Length < 5 || BinaryPrimitives.ReadUInt32LittleEndian(frame) != Magic)
            {
                return null;
            }

            int descriptor = frame[4];
            if((descriptor & ReservedBit) != 0)
            {
                return null;
            }

            bool singleSegment = (descriptor & SingleSegmentBit) != 0;
            int sizeFlag = descriptor >> 6;
            int dictionaryIdFlag = descriptor & 0x03;
            int sizeLength = sizeFlag switch
            {
                0 => singleSegment ? 1 : 0,
                1 => 2,
                2 => 4,
                _ => 8,
            };

            if(sizeLength == 0)
            {
                return null;
            }

            int offset = 5 + (singleSegment ? 0 : 1) + (dictionaryIdFlag == 3 ? 4 : dictionaryIdFlag);
            if(frame.Length < offset + sizeLength)
            {
                return null;
            }

            ReadOnlySpan<byte> size = frame.Slice(offset, sizeLength);
            return sizeLength switch
            {
                1 => size[0],
                2 => BinaryPrimitives.ReadUInt16LittleEndian(size) + 256UL,
                4 => BinaryPrimitives.ReadUInt32LittleEndian(size),
                _ => BinaryPrimitives.ReadUInt64LittleEndian(size),
            };
        }
    }
}
