using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Win32.SafeHandles;

namespace Databento.CSharpApiClient.Caching.Archive.DbnPack
{
    /// <summary>
    /// Reads symbol-days from an open DbnPack file of either version (see <see cref="DbnPackFile"/>). Its index is read when it opens and kept, and each read is a positional read of a day's blocks,
    /// or of the blocks of the slices asked for, so concurrent reads share the handle and take no lock. Dispose it once no read is under way.
    /// </summary>
    internal sealed class DbnPackReader : IDisposable
    {
        private readonly SafeFileHandle handle;

        /// <summary>
        /// Whether disposing the reader closes the handle: not for a reader over a handle the archive catalog keeps
        /// </summary>
        private readonly bool ownsHandle;

        private DbnPackReader(SafeFileHandle handle, DbnPackIndex index, bool ownsHandle)
        {
            this.handle = handle;
            this.Index = index;
            this.ownsHandle = ownsHandle;
        }

        /// <summary>
        /// Gets the index of the file.
        /// </summary>
        public DbnPackIndex Index { get; }

        /// <summary>
        /// Opens a file and reads its index
        /// </summary>
        /// <exception cref="InvalidDataException">The file is no DbnPack file of a version this build reads</exception>
        public static async Task<DbnPackReader> OpenAsync(string path, CancellationToken cancellationToken)
        {
            SafeFileHandle handle = OpenHandle(path);
            try
            {
                return new DbnPackReader(handle, await ReadIndexAsync(handle, path, cancellationToken).ConfigureAwait(false), ownsHandle: true);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Makes a reader over a handle and the index read from it, both kept by the caller: disposing the reader leaves the handle open
        /// </summary>
        public static DbnPackReader Over(SafeFileHandle handle, DbnPackIndex index)
        {
            ArgumentNullException.ThrowIfNull(handle);
            ArgumentNullException.ThrowIfNull(index);
            return new DbnPackReader(handle, index, ownsHandle: false);
        }

        /// <summary>
        /// Opens a file for positional reads, letting other handles read, write and delete it, as a compaction retires a file it replaces
        /// </summary>
        /// <exception cref="FileNotFoundException">The file is gone</exception>
        public static SafeFileHandle OpenHandle(string path)
        {
            return File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous | FileOptions.RandomAccess);
        }

        /// <summary>
        /// Reads and checks the index of an open file
        /// </summary>
        /// <param name="handle">The file's handle, left open</param>
        /// <param name="path">The file's path, which errors name</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <exception cref="InvalidDataException">The file is no DbnPack file of a version this build reads</exception>
        public static async Task<DbnPackIndex> ReadIndexAsync(SafeFileHandle handle, string path, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(handle);
            long fileLength = RandomAccess.GetLength(handle);
            if(fileLength < DbnPackFile.MagicLength + DbnPackFile.TrailerLength)
            {
                throw new InvalidDataException(Invariant($"{Path.GetFileName(path)} is {fileLength} bytes, too short for a DbnPack file."));
            }

            byte[] trailer = new byte[DbnPackFile.TrailerLength];
            await ReadExactlyAsync(handle, trailer, fileLength - trailer.Length, cancellationToken).ConfigureAwait(false);
            byte[] trailingMagic = trailer[(sizeof(long) + sizeof(int))..];
            int formatVersion = GetFormatVersion(trailingMagic);
            if(formatVersion == 0)
            {
                throw new InvalidDataException(Invariant($"{Path.GetFileName(path)} does not end as a DbnPack file of a version this build reads."));
            }

            long indexOffset = BinaryPrimitives.ReadInt64LittleEndian(trailer);
            int indexLength = BinaryPrimitives.ReadInt32LittleEndian(trailer.AsSpan(sizeof(long)));
            if(indexOffset < DbnPackFile.MagicLength || indexLength < 0 || indexOffset + indexLength != fileLength - trailer.Length)
            {
                throw new InvalidDataException(Invariant($"{Path.GetFileName(path)} puts its index at {indexOffset}, {indexLength} bytes, in a file of {fileLength}."));
            }

            byte[] magic = new byte[DbnPackFile.MagicLength];
            await ReadExactlyAsync(handle, magic, 0, cancellationToken).ConfigureAwait(false);
            if(!magic.AsSpan().SequenceEqual(trailingMagic))
            {
                throw new InvalidDataException(Invariant($"{Path.GetFileName(path)} does not start as the DbnPack file its end says it is."));
            }

            byte[] indexBytes = new byte[indexLength];
            await ReadExactlyAsync(handle, indexBytes, indexOffset, cancellationToken).ConfigureAwait(false);
            DbnPackIndex index = DbnPackIndex.Decode(indexBytes, formatVersion, indexOffset);

            // a block is read where the index says, so each must lie between the magic and the index; a DBNPK02 index places its
            // blocks so already
            foreach((string symbol, DbnPackEntry entry) in index.ListByOffset())
            {
                if(entry.BlockOffset < DbnPackFile.MagicLength || entry.DayBlocksLength < 1 || entry.BlockOffset > indexOffset - entry.DayBlocksLength)
                {
                    throw new InvalidDataException(Invariant($"{Path.GetFileName(path)} puts {symbol} day {entry.Day} at {entry.BlockOffset}, {entry.DayBlocksLength} bytes, outside its blocks."));
                }
            }

            return index;
        }

        /// <summary>
        /// Reads one symbol-day's DBN
        /// </summary>
        /// <param name="symbol">Raw symbol</param>
        /// <param name="day">Day of the month</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The day's DBN, uncompressed, header and records, as the day file it was made from holds them; or <c>null</c> when the file does not hold the day</returns>
        /// <exception cref="InvalidDataException">A block does not decode</exception>
        /// <exception cref="ObjectDisposedException">The reader is disposed</exception>
        public async Task<byte[]> ReadDbnAsync(string symbol, int day, CancellationToken cancellationToken)
        {
            DbnPackDayBlocks dayBlocks = await this.ReadBlocksAsync(symbol, day, 0, int.MaxValue, cancellationToken).ConfigureAwait(false);
            if(dayBlocks == null)
            {
                return null;
            }

            byte[] headerBytes = DbnBlock.Decode(dayBlocks.HeaderBlock.Span);
            if(dayBlocks.SliceBlocks.Count == 0)
            {
                return headerBytes;
            }

            byte[][] sliceBytes = new byte[dayBlocks.SliceBlocks.Count][];
            long dbnLength = headerBytes.Length;
            for(int i = 0; i < sliceBytes.Length; ++i)
            {
                sliceBytes[i] = DbnBlock.Decode(dayBlocks.SliceBlocks[i].Span);
                dbnLength += sliceBytes[i].Length;
            }

            if(dbnLength > Array.MaxLength)
            {
                throw new InvalidDataException(Invariant($"{symbol} day {day} decodes to {dbnLength} bytes, more than one array holds."));
            }

            byte[] dbnBytes = GC.AllocateUninitializedArray<byte>((int)dbnLength);
            headerBytes.CopyTo(dbnBytes, 0);
            int at = headerBytes.Length;
            foreach(byte[] sliceDbnBytes in sliceBytes)
            {
                sliceDbnBytes.CopyTo(dbnBytes, at);
                at += sliceDbnBytes.Length;
            }

            return dbnBytes;
        }

        /// <summary>
        /// Reads a symbol-day's header block and the blocks of the slices asked for, undecoded, with one positional read for each run of blocks next to one another: one for a whole day.
        /// A slice after the last asked for is read too when it holds a record whose time falls in an earlier slice, so every record of the slices asked for is among the blocks read.
        /// </summary>
        /// <param name="symbol">Raw symbol</param>
        /// <param name="day">Day of the month</param>
        /// <param name="firstSlice">The first slice asked for</param>
        /// <param name="lastSlice">The last slice asked for. Below <paramref name="firstSlice"/>, no slice is asked for, and the read returns the header block and any later slice that holds a record
        /// of an earlier slice.</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The blocks, or <c>null</c> when the file does not hold the day</returns>
        /// <exception cref="ObjectDisposedException">The reader is disposed</exception>
        public async Task<DbnPackDayBlocks> ReadBlocksAsync(string symbol, int day, int firstSlice, int lastSlice, CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(this.handle.IsClosed, this);
            if(!this.Index.TryLocate(symbol, day, out DbnPackEntry entry))
            {
                return null;
            }

            DbnPackBlock[] blocks = this.Index.GetBlocks(entry).ToArray();
            bool[] isRead = SelectBlocks(blocks, firstSlice, lastSlice);
            int recordCount = 0;
            ReadOnlyMemory<byte> headerBlock = default;
            List<ReadOnlyMemory<byte>> sliceBlocks = new();
            long runOffset = entry.BlockOffset;
            for(int runStart = 0; runStart < blocks.Length;)
            {
                if(!isRead[runStart])
                {
                    runOffset += blocks[runStart].BlockLength;
                    ++runStart;
                    continue;
                }

                int runEnd = runStart;
                long runLength = 0;
                while(runEnd < blocks.Length && isRead[runEnd])
                {
                    runLength += blocks[runEnd].BlockLength;
                    ++runEnd;
                }

                if(runLength > Array.MaxLength)
                {
                    throw new InvalidDataException(Invariant($"{symbol} day {day} has {runLength} bytes of blocks to read, more than one array holds."));
                }

                byte[] runBytes = GC.AllocateUninitializedArray<byte>((int)runLength);
                await ReadExactlyAsync(this.handle, runBytes, runOffset, cancellationToken).ConfigureAwait(false);
                int at = 0;
                for(int i = runStart; i < runEnd; ++i)
                {
                    ReadOnlyMemory<byte> blockBytes = runBytes.AsMemory(at, blocks[i].BlockLength);
                    at += blocks[i].BlockLength;
                    recordCount += blocks[i].RecordCount;
                    if(i == 0)
                    {
                        headerBlock = blockBytes;
                    }
                    else
                    {
                        sliceBlocks.Add(blockBytes);
                    }
                }

                runOffset += runLength;
                runStart = runEnd;
            }

            return new DbnPackDayBlocks(headerBlock, sliceBlocks, recordCount);
        }

        /// <summary>
        /// Reads a symbol-day's header block, then the blocks of the slices asked for, as <see cref="ReadBlocksAsync"/> chooses them, one positional read each and one at a time,
        /// so a read of a whole day holds one block at once rather than all of them
        /// </summary>
        /// <param name="symbol">Raw symbol</param>
        /// <param name="day">Day of the month</param>
        /// <param name="firstSlice">The first slice asked for</param>
        /// <param name="lastSlice">The last slice asked for</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The header block, numbered <see cref="DbnPackFile.HeaderSlice"/>, then each slice read with its number, record count and flag; nothing when the file does not hold
        /// the day</returns>
        /// <exception cref="ObjectDisposedException">The reader is disposed</exception>
        public async IAsyncEnumerable<DbnPackSlice> ReadBlocksOneByOneAsync(
            string symbol,
            int day,
            int firstSlice,
            int lastSlice,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(this.handle.IsClosed, this);
            if(!this.Index.TryLocate(symbol, day, out DbnPackEntry entry))
            {
                yield break;
            }

            DbnPackBlock[] blocks = this.Index.GetBlocks(entry).ToArray();
            bool[] isRead = SelectBlocks(blocks, firstSlice, lastSlice);
            long blockOffset = entry.BlockOffset;
            for(int i = 0; i < blocks.Length; ++i)
            {
                if(isRead[i])
                {
                    byte[] blockBytes = GC.AllocateUninitializedArray<byte>(blocks[i].BlockLength);
                    await ReadExactlyAsync(this.handle, blockBytes, blockOffset, cancellationToken).ConfigureAwait(false);
                    yield return new DbnPackSlice(blocks[i].SliceNumber, blocks[i].RecordCount, blocks[i].HoldsEarlierRecords, blockBytes);
                }

                blockOffset += blocks[i].BlockLength;
            }
        }

        /// <summary>
        /// Reads a symbol-day's blocks, undecoded, with one positional read: its header block, and each slice with its number, record count and flag, as the index gives them.
        /// <see cref="DbnPackFile.WriteAsync"/> writes them back as they are.
        /// </summary>
        /// <param name="symbol">Raw symbol</param>
        /// <param name="day">Day of the month</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The day's blocks, or <c>null</c> when the file does not hold the day</returns>
        /// <exception cref="InvalidOperationException">The file is a <c>DBNPK01</c> file, whose days are one block each, with no slices</exception>
        /// <exception cref="InvalidDataException">The day's blocks are larger than one array holds, or the file ends before them</exception>
        /// <exception cref="ObjectDisposedException">The reader is disposed</exception>
        public async Task<DbnPackDay> ReadDayAsync(string symbol, int day, CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(this.handle.IsClosed, this);
            if(this.Index.FormatVersion == 1)
            {
                throw new InvalidOperationException("A DBNPK01 day is one block, with no header block or slices to give.");
            }

            if(!this.Index.TryLocate(symbol, day, out DbnPackEntry entry))
            {
                return null;
            }

            if(entry.DayBlocksLength > Array.MaxLength)
            {
                throw new InvalidDataException(Invariant($"{symbol} day {day} has {entry.DayBlocksLength} bytes of blocks, more than one array holds."));
            }

            byte[] dayBytes = GC.AllocateUninitializedArray<byte>((int)entry.DayBlocksLength);
            await ReadExactlyAsync(this.handle, dayBytes, entry.BlockOffset, cancellationToken).ConfigureAwait(false);
            DbnPackBlock[] blocks = this.Index.GetBlocks(entry).ToArray();
            List<DbnPackSlice> slices = new(blocks.Length - 1);
            int at = blocks[0].BlockLength;
            for(int i = 1; i < blocks.Length; ++i)
            {
                slices.Add(new DbnPackSlice(blocks[i].SliceNumber, blocks[i].RecordCount, blocks[i].HoldsEarlierRecords, dayBytes.AsMemory(at, blocks[i].BlockLength)));
                at += blocks[i].BlockLength;
            }

            return new DbnPackDay(symbol, day, dayBytes.AsMemory(0, blocks[0].BlockLength), slices);
        }

        public void Dispose()
        {
            if(this.ownsHandle)
            {
                this.handle.Dispose();
            }
        }

        /// <summary>
        /// Chooses which of a day's blocks a read of slices reads: the header block, the slices asked for, and any later slice that holds a record whose time falls in an earlier slice
        /// </summary>
        private static bool[] SelectBlocks(DbnPackBlock[] blocks, int firstSlice, int lastSlice)
        {
            bool[] isRead = new bool[blocks.Length];
            isRead[0] = true;
            for(int i = 1; i < blocks.Length; ++i)
            {
                isRead[i] = (blocks[i].SliceNumber >= firstSlice && blocks[i].SliceNumber <= lastSlice) || (blocks[i].SliceNumber > lastSlice && blocks[i].HoldsEarlierRecords);
            }

            return isRead;
        }

        /// <summary>
        /// Gets the version a magic names: 1 or 2, or 0 for no version this build reads
        /// </summary>
        private static int GetFormatVersion(byte[] magic)
        {
            return magic.AsSpan().SequenceEqual(DbnPackFile.Magic02) ? 2 : magic.AsSpan().SequenceEqual(DbnPackFile.Magic01) ? 1 : 0;
        }

        private static async Task ReadExactlyAsync(SafeFileHandle handle, Memory<byte> buffer, long offset, CancellationToken cancellationToken)
        {
            while(buffer.Length > 0)
            {
                int bytesRead = await RandomAccess.ReadAsync(handle, buffer, offset, cancellationToken).ConfigureAwait(false);
                if(bytesRead == 0)
                {
                    throw new InvalidDataException(Invariant($"The file ends before byte {offset + buffer.Length}."));
                }

                buffer = buffer[bytesRead..];
                offset += bytesRead;
            }
        }
    }

    /// <summary>
    /// The blocks read of one symbol-day, undecoded: its header block, which in a <c>DBNPK01</c> file holds the whole day, then the slice blocks read, in order.
    /// Decoded and put one after another, they are DBN.
    /// </summary>
    /// <param name="HeaderBlock">The day's header block</param>
    /// <param name="SliceBlocks">The slice blocks read, in slice order</param>
    /// <param name="RecordCount">Records the blocks read hold, by the index</param>
    internal sealed record DbnPackDayBlocks(ReadOnlyMemory<byte> HeaderBlock, IReadOnlyList<ReadOnlyMemory<byte>> SliceBlocks, int RecordCount);
}
