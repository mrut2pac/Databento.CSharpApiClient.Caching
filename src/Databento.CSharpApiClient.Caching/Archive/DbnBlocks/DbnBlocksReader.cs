using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.DataModel;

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

                byte[] index = new byte[indexLength];
                await ReadExactlyAsync(handle, index, indexOffset, cancellationToken).ConfigureAwait(false);
                return new DbnBlocksReader(handle, DbnBlocksIndex.Decode(index));
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Reads one symbol-day
        /// </summary>
        /// <param name="format">The schema's day files</param>
        /// <param name="symbol">Raw symbol</param>
        /// <param name="day">Day of the month</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The day's records; empty for a day cached as empty, or <c>null</c> when the file does not hold the day</returns>
        /// <exception cref="InvalidDataException">The block does not decode to DBN of the schema, or holds another count of records than the index</exception>
        public async Task<TRecord[]> ReadSymbolDayAsync<TSource, TRecord>(DayFileFormat<TSource, TRecord> format, string symbol, int day, CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            if(!this.Index.TryLocate(symbol, day, out DbnBlocksEntry entry))
            {
                return null;
            }

            byte[] buffer = ArrayPool<byte>.Shared.Rent(entry.Length);
            byte[] dbn;
            try
            {
                await ReadExactlyAsync(this.handle, buffer.AsMemory(0, entry.Length), entry.Offset, cancellationToken).ConfigureAwait(false);
                dbn = DbnBlock.ToDbn(buffer.AsSpan(0, entry.Length));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            TRecord[] records = new TRecord[entry.RecordCount];
            int read = 0;
            using MemoryStream stream = new(dbn, writable: false);
            try
            {
                await foreach(TRecord record in format.ReadDbn(stream, cancellationToken).ConfigureAwait(false))
                {
                    if(read == records.Length)
                    {
                        throw new InvalidDataException(Invariant($"{symbol} day {day} holds more than the {records.Length} records the index lists."));
                    }

                    records[read++] = record;
                }
            }
            catch(EndOfStreamException ex)
            {
                throw new InvalidDataException(Invariant($"{symbol} day {day} is no DBN: {ex.Message}"), ex);
            }

            return read == records.Length
                ? records
                : throw new InvalidDataException(Invariant($"{symbol} day {day} holds {read} records, the index {records.Length}."));
        }

        /// <summary>
        /// Reads a symbol-day's block as stored, for a rebuild to copy into the next version
        /// </summary>
        public async Task<byte[]> ReadBlockAsync(DbnBlocksEntry entry, CancellationToken cancellationToken)
        {
            byte[] block = new byte[entry.Length];
            await ReadExactlyAsync(this.handle, block, entry.Offset, cancellationToken).ConfigureAwait(false);
            return block;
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
