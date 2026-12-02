using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Win32.SafeHandles;

namespace Databento.CSharpApiClient.Caching.Archive.DbnPack
{
    /// <summary>
    /// Reads symbol-days from an open DbnPack file (see <see cref="DbnPackFile"/>). Its index is read when it opens and kept, and each
    /// read is a positional read of one block, so concurrent reads share the handle and take no lock. Dispose it once no read is under way.
    /// </summary>
    internal sealed class DbnPackReader : IDisposable
    {
        private readonly SafeFileHandle handle;

        private DbnPackReader(SafeFileHandle handle, DbnPackIndex index)
        {
            this.handle = handle;
            this.Index = index;
        }

        /// <summary>
        /// Gets the index of the file.
        /// </summary>
        public DbnPackIndex Index { get; }

        /// <summary>
        /// Opens a file and reads its index
        /// </summary>
        /// <exception cref="InvalidDataException">The file is no DbnPack file</exception>
        public static async Task<DbnPackReader> OpenAsync(string path, CancellationToken cancellationToken)
        {
            SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous | FileOptions.RandomAccess);
            try
            {
                long fileLength = RandomAccess.GetLength(handle);
                if(fileLength < DbnPackFile.Magic.Length + DbnPackFile.TrailerLength)
                {
                    throw new InvalidDataException(Invariant($"{Path.GetFileName(path)} is {fileLength} bytes, too short for a DbnPack file."));
                }

                byte[] trailer = new byte[DbnPackFile.TrailerLength];
                await ReadExactlyAsync(handle, trailer, fileLength - trailer.Length, cancellationToken).ConfigureAwait(false);
                if(!trailer.AsSpan(sizeof(long) + sizeof(int)).SequenceEqual(DbnPackFile.Magic))
                {
                    throw new InvalidDataException(Invariant($"{Path.GetFileName(path)} does not end as a DbnPack file."));
                }

                long indexOffset = BinaryPrimitives.ReadInt64LittleEndian(trailer);
                int indexLength = BinaryPrimitives.ReadInt32LittleEndian(trailer.AsSpan(sizeof(long)));
                if(indexOffset < DbnPackFile.Magic.Length || indexLength < 0 || indexOffset + indexLength != fileLength - trailer.Length)
                {
                    throw new InvalidDataException(Invariant($"{Path.GetFileName(path)} puts its index at {indexOffset}, {indexLength} bytes, in a file of {fileLength}."));
                }

                byte[] magic = new byte[DbnPackFile.Magic.Length];
                await ReadExactlyAsync(handle, magic, 0, cancellationToken).ConfigureAwait(false);
                if(!magic.AsSpan().SequenceEqual(DbnPackFile.Magic))
                {
                    throw new InvalidDataException(Invariant($"{Path.GetFileName(path)} does not start as a DbnPack file."));
                }

                byte[] indexBytes = new byte[indexLength];
                await ReadExactlyAsync(handle, indexBytes, indexOffset, cancellationToken).ConfigureAwait(false);
                DbnPackIndex index = DbnPackIndex.Decode(indexBytes);

                // a block is read where the index says, so each must lie between the magic and the index
                foreach((string symbol, DbnPackEntry entry) in index.ListByOffset())
                {
                    if(entry.BlockOffset < DbnPackFile.Magic.Length || entry.BlockLength < 1 || entry.BlockOffset > indexOffset - entry.BlockLength)
                    {
                        throw new InvalidDataException(Invariant($"{Path.GetFileName(path)} puts {symbol} day {entry.Day} at {entry.BlockOffset}, {entry.BlockLength} bytes, outside its blocks."));
                    }
                }

                return new DbnPackReader(handle, index);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Reads one symbol-day's DBN
        /// </summary>
        /// <param name="symbol">Raw symbol</param>
        /// <param name="day">Day of the month</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The day's DBN, uncompressed, header and records, as the day file it was made from holds them; or <c>null</c> when the
        /// file does not hold the day</returns>
        /// <exception cref="InvalidDataException">The block does not decode</exception>
        /// <exception cref="ObjectDisposedException">The reader is disposed</exception>
        public async Task<byte[]> ReadDbnAsync(string symbol, int day, CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(this.handle.IsClosed, this);
            if(!this.Index.TryLocate(symbol, day, out DbnPackEntry entry))
            {
                return null;
            }

            byte[] blockBuffer = ArrayPool<byte>.Shared.Rent(entry.BlockLength);
            try
            {
                await ReadExactlyAsync(this.handle, blockBuffer.AsMemory(0, entry.BlockLength), entry.BlockOffset, cancellationToken).ConfigureAwait(false);
                return DbnBlock.ToDbn(blockBuffer.AsSpan(0, entry.BlockLength));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(blockBuffer);
            }
        }

        public void Dispose()
        {
            this.handle.Dispose();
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
}
