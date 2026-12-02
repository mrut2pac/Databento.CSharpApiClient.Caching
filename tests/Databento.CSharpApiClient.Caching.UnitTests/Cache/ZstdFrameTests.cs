using System;
using System.IO;
using System.Linq;

using Databento.CSharpApiClient.Caching.Cache;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZstdSharp;

namespace Databento.CSharpApiClient.Caching.UnitTests.Cache
{
    /// <summary>
    /// A zstd frame's header gives its content size only when its writer knew it: a one-shot compression states it, a stream does not,
    /// and zstd's own size call gives a bound in that case, not the size
    /// </summary>
    [TestClass]
    public class ZstdFrameTests
    {
        private const int ZstdLevel = 3;

        [TestMethod]
        [DataRow(0)]
        [DataRow(100)]
        [DataRow(1000)]
        [DataRow(300000)]
        public void StatedContentSize_OneShotFrame_IsItsContentSize(int contentLength)
        {
            byte[] frameBytes;
            using(Compressor compressor = new(ZstdLevel))
            {
                frameBytes = compressor.Wrap(CreateContentBytes(contentLength)).ToArray();
            }

            Assert.AreEqual((ulong)contentLength, ZstdFrame.GetStatedContentSize(frameBytes));
        }

        [TestMethod]
        [DataRow(100)]
        [DataRow(300000)]
        public void StatedContentSize_StreamedFrame_IsNull(int contentLength)
        {
            Assert.IsNull(ZstdFrame.GetStatedContentSize(CompressAsStream(CreateContentBytes(contentLength))));
        }

        [TestMethod]
        [DataRow(new byte[] { 0xC0, 0x00 }, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, 0x0807060504030201UL, DisplayName = "8-byte size after a window descriptor")]
        [DataRow(new byte[] { 0x80, 0x00 }, new byte[] { 0x10, 0x20, 0x30, 0x40 }, 0x40302010UL, DisplayName = "4-byte size after a window descriptor")]
        [DataRow(new byte[] { 0x40, 0x00 }, new byte[] { 0x00, 0x01 }, 512UL, DisplayName = "2-byte size, offset by 256")]
        [DataRow(new byte[] { 0x20 }, new byte[] { 0xFF }, 255UL, DisplayName = "1-byte size of a single segment")]
        [DataRow(new byte[] { 0x23, 0x01, 0x02, 0x03, 0x04 }, new byte[] { 0x07 }, 7UL, DisplayName = "after a 4-byte dictionary id")]
        [DataRow(new byte[] { 0x41, 0x00, 0x09 }, new byte[] { 0x00, 0x00 }, 256UL, DisplayName = "after a window descriptor and a 1-byte dictionary id")]
        public void StatedContentSize_HeaderStatingASize_IsThatSize(byte[] headerBytesBeforeContentSize, byte[] contentSizeField, ulong expectedContentSize)
        {
            byte[] frameBytes = MagicNumberBytes().Concat(headerBytesBeforeContentSize).Concat(contentSizeField).Concat(new byte[] { 0x01, 0x00, 0x00 }).ToArray();

            Assert.AreEqual(expectedContentSize, ZstdFrame.GetStatedContentSize(frameBytes));
        }

        [TestMethod]
        [DataRow(new byte[] { }, DisplayName = "empty")]
        [DataRow(new byte[] { 0x28, 0xB5, 0x2F }, DisplayName = "part of the magic number")]
        [DataRow(new byte[] { 0x28, 0xB5, 0x2F, 0xFD }, DisplayName = "no descriptor")]
        [DataRow(new byte[] { 0x28, 0xB5, 0x2F, 0xFD, 0x80, 0x00, 0x10, 0x20 }, DisplayName = "size cut short")]
        [DataRow(new byte[] { 0x28, 0xB5, 0x2F, 0xFD, 0x28, 0xFF }, DisplayName = "reserved bit set")]
        [DataRow(new byte[] { 0x50, 0x2A, 0x4D, 0x18, 0x00, 0x00, 0x00, 0x00 }, DisplayName = "skippable frame")]
        [DataRow(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 }, DisplayName = "no zstd")]
        public void StatedContentSize_NoReadableSize_IsNull(byte[] frameBytes)
        {
            Assert.IsNull(ZstdFrame.GetStatedContentSize(frameBytes));
        }

        [TestMethod]
        public void GetDecompressedSize_StreamedFrame_IsABoundNotTheSize()
        {
            // why the header is read here: zstd's own call cannot tell a stated size from a bound
            Assert.AreNotEqual(300000UL, Decompressor.GetDecompressedSize(CompressAsStream(CreateContentBytes(300000))));
        }

        private static byte[] MagicNumberBytes()
        {
            return new byte[] { 0x28, 0xB5, 0x2F, 0xFD };
        }

        /// <summary>
        /// Creates content that compresses part way: zeros, then random bytes
        /// </summary>
        private static byte[] CreateContentBytes(int contentLength)
        {
            byte[] contentBytes = new byte[contentLength];
            new Random(7).NextBytes(contentBytes.AsSpan(contentLength / 2));
            return contentBytes;
        }

        private static byte[] CompressAsStream(byte[] contentBytes)
        {
            using MemoryStream frameStream = new();
            using(CompressionStream compressionStream = new(frameStream, ZstdLevel, leaveOpen: true))
            {
                compressionStream.Write(contentBytes);
            }

            return frameStream.ToArray();
        }
    }
}
