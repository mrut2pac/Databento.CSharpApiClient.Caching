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
    /// read is a positional read of one block, so concurrent reads share the handle and take no lock. Each read holds a reference to the
    /// handle, so disposing the reader closes it once the reads under way finish; a read started after that throws <see cref="ObjectDisposedException"/>.
    /// </summary>
    internal sealed class DbnPackReader : IDisposable
    {
        private readonly SafeFileHandle handle;

        /// <summary>
        /// References to the handle: the reader's own, given up by <see cref="Dispose"/>, and one for each read under way. The handle is
        /// closed when it reaches 0.
        /// </summary>
        private int references = 1;

        /// <summary>
        /// 1 once <see cref="Dispose"/> gave up the reader's own reference
        /// </summary>
        private int disposed;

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
                long length = RandomAccess.GetLength(handle);
                if(length < DbnPackFile.Magic.Length + DbnPackFile.TrailerLength)
                {
                    throw new InvalidDataException(Invariant($"{Path.GetFileName(path)} is {length} bytes, too short for a DbnPack file."));
                }

                byte[] trailer = new byte[DbnPackFile.TrailerLength];
                await ReadExactlyAsync(handle, trailer, length - trailer.Length, cancellationToken).ConfigureAwait(false);
                if(!trailer.AsSpan(sizeof(long) + sizeof(int)).SequenceEqual(DbnPackFile.Magic))
                {
                    throw new InvalidDataException(Invariant($"{Path.GetFileName(path)} does not end as a DbnPack file."));
                }

                long indexOffset = BinaryPrimitives.ReadInt64LittleEndian(trailer);
                int indexLength = BinaryPrimitives.ReadInt32LittleEndian(trailer.AsSpan(sizeof(long)));
                if(indexOffset < DbnPackFile.Magic.Length || indexLength < 0 || indexOffset + indexLength != length - trailer.Length)
                {
                    throw new InvalidDataException(Invariant($"{Path.GetFileName(path)} puts its index at {indexOffset}, {indexLength} bytes, in a file of {length}."));
                }

                byte[] magic = new byte[DbnPackFile.Magic.Length];
                await ReadExactlyAsync(handle, magic, 0, cancellationToken).ConfigureAwait(false);
                if(!magic.AsSpan().SequenceEqual(DbnPackFile.Magic))
                {
                    throw new InvalidDataException(Invariant($"{Path.GetFileName(path)} does not start as a DbnPack file."));
                }

                byte[] index = new byte[indexLength];
                await ReadExactlyAsync(handle, index, indexOffset, cancellationToken).ConfigureAwait(false);
                DbnPackIndex decoded = DbnPackIndex.Decode(index);

                // a block is read where the index says, so each must lie between the magic and the index
                foreach((string symbol, DbnPackEntry entry) in decoded.ListByOffset())
                {
                    if(entry.Offset < DbnPackFile.Magic.Length || entry.Length < 1 || entry.Offset > indexOffset - entry.Length)
                    {
                        throw new InvalidDataException(Invariant($"{Path.GetFileName(path)} puts {symbol} day {entry.Day} at {entry.Offset}, {entry.Length} bytes, outside its blocks."));
                    }
                }

                return new DbnPackReader(handle, decoded);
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
            ObjectDisposedException.ThrowIf(!this.TryRent(), this);
            byte[] buffer = null;
            try
            {
                if(!this.Index.TryLocate(symbol, day, out DbnPackEntry entry))
                {
                    return null;
                }

                buffer = ArrayPool<byte>.Shared.Rent(entry.Length);
                await ReadExactlyAsync(this.handle, buffer.AsMemory(0, entry.Length), entry.Offset, cancellationToken).ConfigureAwait(false);
                return DbnBlock.ToDbn(buffer.AsSpan(0, entry.Length));
            }
            finally
            {
                if(buffer != null)
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                this.Return();
            }
        }

        /// <summary>
        /// Gets whether the handle is closed, for tests.
        /// </summary>
        internal bool IsClosed => this.handle.IsClosed;

        /// <summary>
        /// Takes a reference to the handle for a read, unless the count has reached 0: a handle closed, or being closed, is never handed out again
        /// </summary>
        /// <returns>Whether the reference was taken, for the read to give back with <see cref="Return"/></returns>
        internal bool TryRent()
        {
            int count = Volatile.Read(ref this.references);
            while(count > 0)
            {
                int seen = Interlocked.CompareExchange(ref this.references, count + 1, count);
                if(seen == count)
                {
                    return true;
                }

                count = seen;
            }

            return false;
        }

        /// <summary>
        /// Gives back a reference <see cref="TryRent"/> took, or the reader's own; the last one closes the handle
        /// </summary>
        internal void Return()
        {
            if(Interlocked.Decrement(ref this.references) == 0)
            {
                this.handle.Dispose();
            }
        }

        /// <summary>
        /// Gives up the reader's own reference, once: the handle is closed now, or when the last read under way gives its reference back
        /// </summary>
        public void Dispose()
        {
            if(Interlocked.Exchange(ref this.disposed, 1) == 0)
            {
                this.Return();
            }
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
