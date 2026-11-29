using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Win32.SafeHandles;

namespace Databento.CSharpApiClient.Caching.Archive.DbnBlocks
{
    /// <summary>
    /// Reads symbol-days from an open DBN blocks archive file (see <see cref="DbnBlocksFile"/>). Its index is read when it opens and kept, and each
    /// read is a positional read of one block, so concurrent reads share the handle and take no lock. Dispose it once no read is under way.
    /// </summary>
    internal sealed class DbnBlocksReader : IDisposable
    {
        private readonly SafeFileHandle handle;

        private DbnBlocksReader(SafeFileHandle handle, DbnBlocksIndex index)
        {
            this.handle = handle;
            this.Index = index;
        }

        /// <summary>
        /// Gets the index of the file.
        /// </summary>
        public DbnBlocksIndex Index { get; }

        /// <summary>
        /// Opens a file and reads its index
        /// </summary>
        /// <exception cref="InvalidDataException">The file is no DBN blocks archive file</exception>
        public static async Task<DbnBlocksReader> OpenAsync(string path, CancellationToken cancellationToken)
        {
            SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous | FileOptions.RandomAccess);
            try
            {
                long length = RandomAccess.GetLength(handle);
                if(length < DbnBlocksFile.Magic.Length + DbnBlocksFile.TrailerLength)
                {
                    throw new InvalidDataException(Invariant($"{Path.GetFileName(path)} is {length} bytes, too short for a DBN blocks archive file."));
                }

                byte[] trailer = new byte[DbnBlocksFile.TrailerLength];
                await ReadExactlyAsync(handle, trailer, length - trailer.Length, cancellationToken).ConfigureAwait(false);
                if(!trailer.AsSpan(sizeof(long) + sizeof(int)).SequenceEqual(DbnBlocksFile.Magic))
                {
                    throw new InvalidDataException(Invariant($"{Path.GetFileName(path)} does not end as a DBN blocks archive file."));
                }

                long indexOffset = BinaryPrimitives.ReadInt64LittleEndian(trailer);
                int indexLength = BinaryPrimitives.ReadInt32LittleEndian(trailer.AsSpan(sizeof(long)));
                if(indexOffset < DbnBlocksFile.Magic.Length || indexLength < 0 || indexOffset + indexLength != length - trailer.Length)
                {
                    throw new InvalidDataException(Invariant($"{Path.GetFileName(path)} puts its index at {indexOffset}, {indexLength} bytes, in a file of {length}."));
                }

                byte[] magic = new byte[DbnBlocksFile.Magic.Length];
                await ReadExactlyAsync(handle, magic, 0, cancellationToken).ConfigureAwait(false);
                if(!magic.AsSpan().SequenceEqual(DbnBlocksFile.Magic))
                {
                    throw new InvalidDataException(Invariant($"{Path.GetFileName(path)} does not start as a DBN blocks archive file."));
                }

                byte[] index = new byte[indexLength];
                await ReadExactlyAsync(handle, index, indexOffset, cancellationToken).ConfigureAwait(false);
                DbnBlocksIndex decoded = DbnBlocksIndex.Decode(index);

                // a block is read where the index says, so each must lie between the magic and the index
                foreach((string symbol, DbnBlocksEntry entry) in decoded.ListByOffset())
                {
                    if(entry.Offset < DbnBlocksFile.Magic.Length || entry.Length < 1 || entry.Offset > indexOffset - entry.Length)
                    {
                        throw new InvalidDataException(Invariant($"{Path.GetFileName(path)} puts {symbol} day {entry.Day} at {entry.Offset}, {entry.Length} bytes, outside its blocks."));
                    }
                }

                return new DbnBlocksReader(handle, decoded);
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
            if(!this.Index.TryLocate(symbol, day, out DbnBlocksEntry entry))
            {
                return null;
            }

            byte[] buffer = ArrayPool<byte>.Shared.Rent(entry.Length);
            try
            {
                await ReadExactlyAsync(this.handle, buffer.AsMemory(0, entry.Length), entry.Offset, cancellationToken).ConfigureAwait(false);
                return DbnBlock.ToDbn(buffer.AsSpan(0, entry.Length));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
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
                int read = await RandomAccess.ReadAsync(handle, buffer, offset, cancellationToken).ConfigureAwait(false);
                if(read == 0)
                {
                    throw new InvalidDataException(Invariant($"The file ends before byte {offset + buffer.Length}."));
                }

                buffer = buffer[read..];
                offset += read;
            }
        }
    }
}
