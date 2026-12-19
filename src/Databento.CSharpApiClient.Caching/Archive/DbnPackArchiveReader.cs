using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive.DbnPack;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.DataModel;

namespace Databento.CSharpApiClient.Caching.Archive
{
    /// <summary>
    /// Reads symbol-days from an open <see cref="ArchiveFormat.DbnPack"/> archive file of the cache, of either version, its records parsed from each block's DBN as a day file's are:
    /// a day's slices decoded and parsed in parallel, up to a cap per read, and a read of a range only the slices it covers. Reads take no lock, so concurrent callers share one reader.
    /// </summary>
    /// <typeparam name="TSource">Record interface</typeparam>
    /// <typeparam name="TRecord">Record type a read returns</typeparam>
    internal sealed class DbnPackArchiveReader<TSource, TRecord> : IArchiveFileReader<TRecord>
        where TSource : class, IRecord
        where TRecord : class, TSource
    {
        private readonly DbnPackReader reader;

        private readonly DayFileFormat<TSource, TRecord> dayFileFormat;

        private readonly int maxSliceDecodesPerRead;

        private DbnPackArchiveReader(DbnPackReader reader, DayFileFormat<TSource, TRecord> dayFileFormat, ArchiveIndex index, int maxSliceDecodesPerRead)
        {
            this.reader = reader;
            this.dayFileFormat = dayFileFormat;
            this.Index = index;
            this.maxSliceDecodesPerRead = maxSliceDecodesPerRead;
        }

        /// <inheritdoc/>
        public ArchiveIndex Index { get; }

        /// <summary>
        /// Gets about how many bytes of heap the open file keeps: the DbnPack index of where each block sits, and the cache's <see cref="ArchiveIndex"/> of the same symbol-days.
        /// </summary>
        public long EstimatedMemoryBytes => EstimateMemoryBytes(this.reader.Index, this.Index);

        /// <summary>
        /// Gets the file's DbnPack version, 1 or 2.
        /// </summary>
        internal int FormatVersion => this.reader.Index.FormatVersion;

        /// <summary>
        /// Opens a file and reads its index
        /// </summary>
        /// <param name="path">Full path of the file</param>
        /// <param name="dayFileFormat">The schema's day files</param>
        /// <param name="maxSliceDecodesPerRead">How many of a day's slices one read decodes and parses at once, 1 or more</param>
        /// <exception cref="FileNotFoundException">The file is gone</exception>
        /// <exception cref="InvalidDataException">The file is no DbnPack file of the cache, or its index disagrees with its blocks</exception>
        public static async Task<DbnPackArchiveReader<TSource, TRecord>> OpenAsync(string path, DayFileFormat<TSource, TRecord> dayFileFormat, int maxSliceDecodesPerRead)
        {
            ArgumentNullException.ThrowIfNull(dayFileFormat);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSliceDecodesPerRead);
            DbnPackReader reader = await DbnPackReader.OpenAsync(path, CancellationToken.None).ConfigureAwait(false);
            try
            {
                return new DbnPackArchiveReader<TSource, TRecord>(reader, dayFileFormat, CreateArchiveIndex(path, reader.Index, dayFileFormat), maxSliceDecodesPerRead);
            }
            catch
            {
                reader.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Makes a reader over a handle the archive catalog keeps and the indexes it read from it: disposing the reader leaves the handle open
        /// </summary>
        /// <param name="handle">The file's handle</param>
        /// <param name="dbnPackIndex">The file's DbnPack index</param>
        /// <param name="index">The cache's index of the file, from <see cref="CreateArchiveIndex"/></param>
        /// <param name="dayFileFormat">The schema's day files</param>
        /// <param name="maxSliceDecodesPerRead">How many of a day's slices one read decodes and parses at once, 1 or more</param>
        public static DbnPackArchiveReader<TSource, TRecord> Over(
            DbnPackFileHandle handle,
            DbnPackIndex dbnPackIndex,
            ArchiveIndex index,
            DayFileFormat<TSource, TRecord> dayFileFormat,
            int maxSliceDecodesPerRead)
        {
            ArgumentNullException.ThrowIfNull(handle);
            ArgumentNullException.ThrowIfNull(dayFileFormat);
            return new DbnPackArchiveReader<TSource, TRecord>(DbnPackReader.Over(handle.Handle, dbnPackIndex), dayFileFormat, index, maxSliceDecodesPerRead);
        }

        /// <summary>
        /// Makes the cache's index of a DbnPack file from its DbnPack index, checking the file is one of the schema
        /// </summary>
        /// <param name="path">The file's path, which errors name</param>
        /// <param name="dbnPackIndex">The file's DbnPack index</param>
        /// <param name="dayFileFormat">The schema's day files</param>
        /// <exception cref="InvalidDataException">The file is no DbnPack file of the schema, or lists a day its month cannot hold</exception>
        public static ArchiveIndex CreateArchiveIndex(string path, DbnPackIndex dbnPackIndex, DayFileFormat<TSource, TRecord> dayFileFormat)
        {
            ArgumentNullException.ThrowIfNull(dbnPackIndex);
            ArgumentNullException.ThrowIfNull(dayFileFormat);
            ArchiveFileIdentity identity = ArchiveIndex.FromJson(dbnPackIndex.Metadata).Identity;
            if(identity.Format != ArchiveFormat.DbnPack || !string.Equals(identity.Schema, dayFileFormat.Schema, StringComparison.Ordinal))
            {
                throw new InvalidDataException(Invariant($"{Path.GetFileName(path)} says it is a {identity.Format} file of {identity.Schema}, not a DbnPack file of {dayFileFormat.Schema}."));
            }

            try
            {
                return new ArchiveIndex(identity, dbnPackIndex.ListByOffset().Select(entry => new ArchiveIndexEntry(entry.Symbol, entry.Entry.Day, entry.Entry.RecordCount)));
            }
            catch(ArgumentException ex)
            {
                throw new InvalidDataException(Invariant($"{Path.GetFileName(path)} lists a symbol-day {identity.Year}-{identity.Month:00} cannot hold: {ex.Message}"), ex);
            }
        }

        /// <summary>
        /// Gets about how many bytes of heap a DbnPack file's indexes keep: its DbnPack index of where each block sits, and the cache's <see cref="ArchiveIndex"/> of the same symbol-days
        /// </summary>
        public static long EstimateMemoryBytes(DbnPackIndex dbnPackIndex, ArchiveIndex index)
        {
            ArgumentNullException.ThrowIfNull(dbnPackIndex);
            ArgumentNullException.ThrowIfNull(index);
            return dbnPackIndex.EstimatedMemoryBytes + ((long)index.Entries.Count * ArchiveFile.BytesPerIndexedDay);
        }

        /// <inheritdoc/>
        public async Task<TRecord[]> ReadSymbolDayAsync(string symbol, DateTime date, ArchiveTimeRange? range = null)
        {
            this.Index.Identity.ThrowIfNotInMonth(date);

            if(!this.Index.TryLocate(symbol, date.Day, out _))
            {
                return null;
            }

            return await ReadRecordsAsync(this.reader, this.dayFileFormat, symbol, date, range, this.maxSliceDecodesPerRead, CancellationToken.None).ConfigureAwait(false);
        }

        /// <summary>
        /// Reads a symbol-day's records a slice at a time, as <see cref="ReadSliceRecordsAsync"/> does
        /// </summary>
        /// <param name="symbol">Raw symbol</param>
        /// <param name="date">The UTC day, in the file's month</param>
        /// <param name="range">The time range wanted, or <c>null</c> for the whole day</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>Each slice's records, in order, none empty</returns>
        /// <exception cref="ArgumentException">The day is not in the file's month</exception>
        internal IAsyncEnumerable<TRecord[]> ReadSymbolDaySlicesAsync(string symbol, DateTime date, ArchiveTimeRange? range, CancellationToken cancellationToken)
        {
            this.Index.Identity.ThrowIfNotInMonth(date);
            return ReadSliceRecordsAsync(this.reader, this.dayFileFormat, symbol, date, range, cancellationToken);
        }

        /// <summary>
        /// Reads a symbol-day's records from a DbnPack file of either version: a day's slices decoded and parsed in parallel, up to a cap, and a read of a range only the slices it covers
        /// </summary>
        /// <param name="reader">The file</param>
        /// <param name="dayFileFormat">The schema's day files</param>
        /// <param name="symbol">Raw symbol</param>
        /// <param name="date">The UTC day</param>
        /// <param name="range">The time range wanted, or <c>null</c> for the whole day</param>
        /// <param name="maxSliceDecodesPerRead">How many of the day's slices are decoded and parsed at once, 1 or more</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The records, in the order they were written; empty when the file does not hold the day</returns>
        /// <exception cref="InvalidDataException">A block does not decode, the bytes are no DBN of the schema, or the records read are not as many as the index says</exception>
        internal static async Task<TRecord[]> ReadRecordsAsync(
            DbnPackReader reader,
            DayFileFormat<TSource, TRecord> dayFileFormat,
            string symbol,
            DateTime date,
            ArchiveTimeRange? range,
            int maxSliceDecodesPerRead,
            CancellationToken cancellationToken)
        {
            (int firstSlice, int lastSlice) = GetSlices(reader.Index.SliceLength, date, range);
            DbnPackDayBlocks dayBlocks = await reader.ReadBlocksAsync(symbol, date.Day, firstSlice, lastSlice, cancellationToken).ConfigureAwait(false);
            if(dayBlocks == null)
            {
                return Array.Empty<TRecord>();
            }

            byte[] headerDbnBytes = DbnBlock.Decode(dayBlocks.HeaderBlock.Span);
            TRecord[][] sliceRecords = new TRecord[Math.Max(1, dayBlocks.SliceBlocks.Count)][];
            if(dayBlocks.SliceBlocks.Count == 0)
            {
                // a DBNPK01 day, whole in its one block, or a DBNPK02 day of no records in the range
                sliceRecords[0] = await ParseAsync(dayFileFormat, symbol, date, headerDbnBytes, ReadOnlyMemory<byte>.Empty).ConfigureAwait(false);
            }
            else if(dayBlocks.SliceBlocks.Count == 1 || maxSliceDecodesPerRead == 1)
            {
                for(int i = 0; i < dayBlocks.SliceBlocks.Count; ++i)
                {
                    sliceRecords[i] = await ParseAsync(dayFileFormat, symbol, date, headerDbnBytes, dayBlocks.SliceBlocks[i]).ConfigureAwait(false);
                }
            }
            else
            {
                ParallelOptions parallelOptions = new() { MaxDegreeOfParallelism = maxSliceDecodesPerRead, CancellationToken = cancellationToken };
                await Parallel.ForEachAsync(Enumerable.Range(0, dayBlocks.SliceBlocks.Count), parallelOptions, async (i, _) =>
                {
                    sliceRecords[i] = await ParseAsync(dayFileFormat, symbol, date, headerDbnBytes, dayBlocks.SliceBlocks[i]).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }

            // sized by the blocks, not the index's count, which a corrupt file could make anything
            int recordCount = sliceRecords.Sum(records => records.Length);
            if(recordCount != dayBlocks.RecordCount)
            {
                throw new InvalidDataException(Invariant($"{symbol} {date:yyyy-MM-dd} holds {recordCount} records, the index {dayBlocks.RecordCount}."));
            }

            return sliceRecords.Length == 1 ? sliceRecords[0] : sliceRecords.SelectMany(records => records).ToArray();
        }

        /// <summary>
        /// Reads a symbol-day's records a slice at a time, each slice's block read, decoded and parsed only once the one before has been handed out, so a read of a whole day holds one slice
        /// at once; a read of a range reads only the slices it covers, as <see cref="ReadRecordsAsync"/> does
        /// </summary>
        /// <param name="reader">The file</param>
        /// <param name="dayFileFormat">The schema's day files</param>
        /// <param name="symbol">Raw symbol</param>
        /// <param name="date">The UTC day</param>
        /// <param name="range">The time range wanted, or <c>null</c> for the whole day</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>Each slice's records, in order, none empty; nothing when the file does not hold the day or it holds no records</returns>
        /// <exception cref="InvalidDataException">A block does not decode, the bytes are no DBN of the schema, or a slice's records are not as many as the index says</exception>
        internal static async IAsyncEnumerable<TRecord[]> ReadSliceRecordsAsync(
            DbnPackReader reader,
            DayFileFormat<TSource, TRecord> dayFileFormat,
            string symbol,
            DateTime date,
            ArchiveTimeRange? range,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            (int firstSlice, int lastSlice) = GetSlices(reader.Index.SliceLength, date, range);
            byte[] headerDbnBytes = null;
            bool sliceRead = false;
            await foreach(DbnPackSlice block in reader.ReadBlocksOneByOneAsync(symbol, date.Day, firstSlice, lastSlice, cancellationToken).ConfigureAwait(false))
            {
                if(headerDbnBytes == null)
                {
                    headerDbnBytes = DbnBlock.Decode(block.Block.Span);
                    continue;
                }

                sliceRead = true;
                TRecord[] records = await ParseAsync(dayFileFormat, symbol, date, headerDbnBytes, block.Block).ConfigureAwait(false);
                if(records.Length != block.RecordCount)
                {
                    throw new InvalidDataException(Invariant($"{symbol} {date:yyyy-MM-dd} slice {block.SliceNumber} holds {records.Length} records, the index {block.RecordCount}."));
                }

                yield return records;
            }

            if(headerDbnBytes != null && !sliceRead)
            {
                // a DBNPK01 day, whole in its one block, or a DBNPK02 day of no records in the range
                TRecord[] records = await ParseAsync(dayFileFormat, symbol, date, headerDbnBytes, ReadOnlyMemory<byte>.Empty).ConfigureAwait(false);
                if(records.Length > 0)
                {
                    yield return records;
                }
            }
        }

        /// <summary>
        /// Reads a symbol-day's blocks, undecoded, for compaction to copy into a new file as they are: only when the file is a <c>DBNPK02</c> file of the slice length the schema gets today,
        /// and the day's blocks are as compaction writes them today (<see cref="DbnPackArchive.IsAsWrittenNow"/>)
        /// </summary>
        /// <param name="symbol">Raw symbol</param>
        /// <param name="date">The UTC day, in the file's month</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The day to copy, or <c>null</c> when the file does not hold the day or the day must be encoded again</returns>
        /// <exception cref="ArgumentException">The day is not in the file's month</exception>
        /// <exception cref="InvalidDataException">The day's blocks cannot be read, or its header block does not decode</exception>
        internal async Task<DbnPackArchiveDay<TSource>> ReadBlocksToCopyAsync(string symbol, DateTime date, CancellationToken cancellationToken)
        {
            if(this.reader.Index.FormatVersion != 2 || this.reader.Index.SliceLength != DbnPackArchive.GetSliceLength(this.dayFileFormat.Schema))
            {
                this.Index.Identity.ThrowIfNotInMonth(date);
                return null;
            }

            DbnPackDay day = await this.ReadDayBlocksAsync(symbol, date, cancellationToken).ConfigureAwait(false);
            return day != null && DbnPackArchive.IsAsWrittenNow(day) ? DbnPackArchiveDay<TSource>.Copied(symbol, date, day, this.reader.Index.SliceLength) : null;
        }

        /// <summary>
        /// Reads a symbol-day's blocks of a <c>DBNPK02</c> file, undecoded, as <see cref="DbnPackReader.ReadDayAsync"/> does
        /// </summary>
        /// <returns>The blocks, or <c>null</c> when the file does not hold the day</returns>
        /// <exception cref="ArgumentException">The day is not in the file's month</exception>
        /// <exception cref="InvalidDataException">The day's blocks cannot be read</exception>
        /// <exception cref="InvalidOperationException">The file is a <c>DBNPK01</c> file</exception>
        internal Task<DbnPackDay> ReadDayBlocksAsync(string symbol, DateTime date, CancellationToken cancellationToken)
        {
            this.Index.Identity.ThrowIfNotInMonth(date);
            return this.reader.ReadDayAsync(symbol, date.Day, cancellationToken);
        }

        /// <inheritdoc/>
        public ValueTask DisposeAsync()
        {
            this.reader.Dispose();
            return ValueTask.CompletedTask;
        }

        /// <summary>
        /// Gets the slices a range covers: those its start and end fall in, and those between; all of them for no range, or a file of whole-day blocks
        /// </summary>
        private static (int FirstSlice, int LastSlice) GetSlices(DbnPackSliceLength sliceLength, DateTime date, ArchiveTimeRange? range)
        {
            if(range == null || sliceLength == DbnPackSliceLength.Day)
            {
                return (0, int.MaxValue);
            }

            long sliceTicks = DbnPackSliceLengths.GetDuration(sliceLength).Ticks;
            int lastSliceOfDay = DbnPackSliceLengths.GetSliceCount(sliceLength) - 1;
            long startTicks = range.Value.StartUtc.Ticks - date.Date.Ticks;
            long endTicks = range.Value.EndUtc.Ticks - date.Date.Ticks;
            int firstSlice = startTicks <= 0 ? 0 : (int)Math.Min(startTicks / sliceTicks, lastSliceOfDay);
            int lastSlice = endTicks <= 0 ? -1 : (int)Math.Min((endTicks - 1) / sliceTicks, lastSliceOfDay);
            return (firstSlice, lastSlice);
        }

        /// <summary>
        /// Parses the records of a DBN made of a day's header and the records of one of its slices, or of the header block alone when it holds the whole day.
        /// The slice decodes after the header into a buffer rented from the shared pool, given back once its records are parsed, so a read takes no fresh memory the size of the day.
        /// </summary>
        /// <param name="dayFileFormat">The schema's day files</param>
        /// <param name="symbol">Raw symbol, for the message of a failure</param>
        /// <param name="date">The day, for the message of a failure</param>
        /// <param name="headerDbnBytes">The day's DBN header, decoded</param>
        /// <param name="sliceBlock">The slice's block, undecoded, or empty for the header block alone</param>
        /// <exception cref="InvalidDataException">The block does not decode, or the bytes are no DBN of the schema</exception>
        private static async Task<TRecord[]> ParseAsync(DayFileFormat<TSource, TRecord> dayFileFormat, string symbol, DateTime date, byte[] headerDbnBytes, ReadOnlyMemory<byte> sliceBlock)
        {
            byte[] dbnBuffer = headerDbnBytes;
            int dbnLength = headerDbnBytes.Length;
            bool dbnBufferRented = false;
            if(!sliceBlock.IsEmpty)
            {
                dbnBuffer = DbnBlock.DecodeAfter(sliceBlock.Span, headerDbnBytes, out dbnLength, out dbnBufferRented);
            }

            try
            {
                List<TRecord> records = new();
                using(MemoryStream dbnStream = new(dbnBuffer, 0, dbnLength, writable: false))
                {
                    try
                    {
                        await foreach(TRecord record in dayFileFormat.ReadDbn(dbnStream, CancellationToken.None).ConfigureAwait(false))
                        {
                            records.Add(record);
                        }
                    }
                    catch(EndOfStreamException ex)
                    {
                        throw new InvalidDataException(Invariant($"{symbol} {date:yyyy-MM-dd} is no DBN of {dayFileFormat.Schema}: {ex.Message}"), ex);
                    }
                }

                return records.ToArray();
            }
            finally
            {
                if(dbnBufferRented)
                {
                    ArrayPool<byte>.Shared.Return(dbnBuffer);
                }
            }
        }
    }
}
