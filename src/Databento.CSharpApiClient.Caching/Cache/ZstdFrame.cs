using System;
using System.Buffers.Binary;

namespace Databento.CSharpApiClient.Caching.Cache
{
    /// <summary>
    /// Reads the header of a zstd frame (RFC 8878, section 3.1.1.1) for the content size it states. A frame compressed in one call states it; one written through a stream does not,
    /// and zstd's own <c>Decompressor.GetDecompressedSize</c> then gives a bound, not the size.
    /// </summary>
    internal static class ZstdFrame
    {
        private const uint FrameMagicNumber = 0xFD2FB528;

        /// <summary>
        /// Length of the magic number and the frame header descriptor, the part of the header every frame has
        /// </summary>
        private const int FixedHeaderLength = 5;

        private const int DescriptorReservedBit = 0x08;

        private const int DescriptorSingleSegmentBit = 0x20;

        /// <summary>
        /// Gets the most bytes a zstd frame's header takes: its magic number, descriptor, window descriptor, dictionary id and content size.
        /// </summary>
        public const int MaxHeaderLength = 18;

        /// <summary>
        /// Tells whether bytes start a zstd frame whose header can be read: its magic number, and a descriptor with its reserved bit clear
        /// </summary>
        /// <param name="frameBytes">The frame's bytes, or at least its first five</param>
        public static bool StartsFrame(ReadOnlySpan<byte> frameBytes)
        {
            return frameBytes.Length >= FixedHeaderLength
                && BinaryPrimitives.ReadUInt32LittleEndian(frameBytes) == FrameMagicNumber
                && (frameBytes[4] & DescriptorReservedBit) == 0;
        }

        /// <summary>
        /// Gets the content size a zstd frame's header states
        /// </summary>
        /// <param name="frameBytes">The frame's bytes, or at least its header</param>
        /// <returns>The size, or <c>null</c> when the header states none, or the bytes start no zstd frame whose header can be read</returns>
        public static ulong? GetStatedContentSize(ReadOnlySpan<byte> frameBytes)
        {
            if(frameBytes.Length < FixedHeaderLength || BinaryPrimitives.ReadUInt32LittleEndian(frameBytes) != FrameMagicNumber)
            {
                return null;
            }

            int headerDescriptor = frameBytes[4];
            if((headerDescriptor & DescriptorReservedBit) != 0)
            {
                return null;
            }

            bool singleSegment = (headerDescriptor & DescriptorSingleSegmentBit) != 0;
            int contentSizeFlag = headerDescriptor >> 6;
            int dictionaryIdFlag = headerDescriptor & 0x03;
            int contentSizeFieldLength = contentSizeFlag switch
            {
                0 => singleSegment ? 1 : 0,
                1 => 2,
                2 => 4,
                _ => 8,
            };

            if(contentSizeFieldLength == 0)
            {
                return null;
            }

            int windowDescriptorLength = singleSegment ? 0 : 1;
            int dictionaryIdLength = dictionaryIdFlag == 3 ? 4 : dictionaryIdFlag;
            int contentSizeFieldOffset = FixedHeaderLength + windowDescriptorLength + dictionaryIdLength;
            if(frameBytes.Length < contentSizeFieldOffset + contentSizeFieldLength)
            {
                return null;
            }

            ReadOnlySpan<byte> contentSizeField = frameBytes.Slice(contentSizeFieldOffset, contentSizeFieldLength);
            return contentSizeFieldLength switch
            {
                1 => contentSizeField[0],
                2 => BinaryPrimitives.ReadUInt16LittleEndian(contentSizeField) + 256UL,
                4 => BinaryPrimitives.ReadUInt32LittleEndian(contentSizeField),
                _ => BinaryPrimitives.ReadUInt64LittleEndian(contentSizeField),
            };
        }
    }
}
