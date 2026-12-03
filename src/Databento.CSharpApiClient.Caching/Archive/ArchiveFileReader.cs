using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive.Columns;
using Databento.CSharpApiClient.Caching.Archive.Schemas;
using Databento.CSharpApiClient.DataModel;

using Parquet;

namespace Databento.CSharpApiClient.Caching.Archive
{
    /// <summary>
    /// Reads symbol-days from an open archive file (see <see cref="ArchiveFile.OpenAsync{TSource, TRecord}(string, ArchiveRecordSchema{TSource, TRecord})"/>).
    /// A read checks every row it returns is of the day asked for; it does not decode the symbol column, as a compaction's default
    /// verification compares every record of a Parquet file read back with its source, which rows of another symbol fail (a file compacted with
    /// <see cref="ArchiveVerification.CountsOnly"/> or <see cref="ArchiveVerification.None"/> has no such check). Reads take turns on the one
    /// file handle, so concurrent callers can share a reader; the last row group decoded is kept, in arrays rented from the pool, so
    /// reading days in index order decodes each once.
    /// </summary>
    /// <typeparam name="TSource">Record interface the file was written from</typeparam>
    /// <typeparam name="TRecord">Record type a read returns</typeparam>
    internal sealed class ArchiveFileReader<TSource, TRecord> : IArchiveFileReader<TRecord>
        where TSource : class, IRecord
        where TRecord : class, TSource
    {
        private readonly ParquetReader reader;

        private readonly ArchiveRecordSchema<TSource, TRecord> schema;

        /// <summary>
        /// File row each row group starts at
        /// </summary>
        private readonly long[] rowGroupStarts;

        /// <summary>
        /// Lets one read at a time use the file handle and <see cref="lastDecodedRowGroup"/>; disposing takes it too, so it waits for a read in progress
        /// </summary>
        private readonly SemaphoreSlim readLock = new(1, 1);

        /// <summary>
        /// The row group the last read decoded, or <c>null</c> before the first read
        /// </summary>
        private DecodedRowGroup lastDecodedRowGroup;

        private bool disposed;

        internal ArchiveFileReader(ParquetReader reader, ArchiveRecordSchema<TSource, TRecord> schema, ArchiveIndex index, long[] rowGroupStarts)
        {
            this.reader = reader;
            this.schema = schema;
            this.Index = index;
            this.rowGroupStarts = rowGroupStarts;
            this.EstimatedMemoryBytes = ((long)rowGroupStarts.Length * reader.Schema.GetDataFields().Length * ArchiveFile.BytesPerColumnChunk)
                + ((long)index.Entries.Count * ArchiveFile.BytesPerIndexedDay)
                + (LargestRowGroupRowCount(rowGroupStarts, index.RowCount) * ArchiveFile.BytesPerDecodedRow);
        }

        /// <summary>
        /// Gets the index of the file.
        /// </summary>
        public ArchiveIndex Index { get; }

        /// <summary>
        /// Gets about how many bytes of heap the open file keeps: its Parquet footer, one entry per column of each row group, its index, and
        /// the row group the last read decoded, counted as its largest.
        /// </summary>
        public long EstimatedMemoryBytes { get; }

        /// <summary>
        /// Gets how many times a read decoded a row group, so a test can tell a row group is decoded once for the days that share it.
        /// </summary>
        internal int RowGroupsDecoded { get; private set; }

        /// <summary>
        /// Reads one symbol-day
        /// </summary>
        /// <param name="symbol">Databento raw symbol</param>
        /// <param name="date">UTC day, in the file's month</param>
        /// <param name="range">Ignored: a Parquet file reads a symbol-day whole</param>
        /// <returns>The day's records, each carrying <paramref name="symbol"/>; empty for a day cached as empty, or <c>null</c> when the file does not hold the day</returns>
        /// <exception cref="InvalidDataException">The rows the index points at belong to another day</exception>
        public async Task<TRecord[]> ReadSymbolDayAsync(string symbol, DateTime date, ArchiveTimeRange? range = null)
        {
            ArchiveFileIdentity identity = this.Index.Identity;
            if(date.Year != identity.Year || date.Month != identity.Month)
            {
                throw new ArgumentException(Invariant($"{date:yyyy-MM-dd} is not in {identity.Year}-{identity.Month:00}, the month of this file."), nameof(date));
            }

            if(!this.Index.TryLocate(symbol, date.Day, out ArchiveDayLocation location))
            {
                return null;
            }

            TRecord[] records = new TRecord[location.RecordCount];
            if(records.Length == 0)
            {
                return records;
            }

            long dayEnd = location.FirstRow + location.RecordCount;
            DateOnly day = DateOnly.FromDateTime(date);
            int recordsFilled = 0;

            // the row group the day starts in: the last one starting at or before its first row
            int rowGroupIndex = Array.BinarySearch(this.rowGroupStarts, location.FirstRow);
            if(rowGroupIndex < 0)
            {
                rowGroupIndex = ~rowGroupIndex - 1;
            }

            await this.readLock.WaitAsync().ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(this.disposed, this);

                for(; rowGroupIndex < this.rowGroupStarts.Length && recordsFilled < records.Length; ++rowGroupIndex)
                {
                    // the file's row count is the index's, checked when the file was opened
                    long groupStart = this.rowGroupStarts[rowGroupIndex];
                    long groupEnd = rowGroupIndex + 1 < this.rowGroupStarts.Length ? this.rowGroupStarts[rowGroupIndex + 1] : this.Index.RowCount;
                    if(groupEnd <= location.FirstRow)
                    {
                        // an empty row group starting at the same row as the next one
                        continue;
                    }

                    int firstRowInGroup = (int)(Math.Max(location.FirstRow, groupStart) - groupStart);
                    int runRowCount = (int)(Math.Min(dayEnd, groupEnd) - groupStart) - firstRowInGroup;
                    try
                    {
                        DecodedRowGroup decodedRowGroup = await this.GetDecodedRowGroupAsync(rowGroupIndex).ConfigureAwait(false);
                        this.FillRows(decodedRowGroup, firstRowInGroup, records, recordsFilled, runRowCount, symbol, day);
                    }
                    catch(Exception ex) when(ex is IndexOutOfRangeException || ex is OverflowException || ex is FormatException)
                    {
                        // what Parquet.Net's decoders throw on a damaged page; a fault of this code is left to reach the caller
                        throw new InvalidDataException(Invariant($"Row group {rowGroupIndex} cannot be read: {ex.Message}"), ex);
                    }

                    recordsFilled += runRowCount;
                }
            }
            finally
            {
                this.readLock.Release();
            }

            return records;
        }

        public async ValueTask DisposeAsync()
        {
            // the semaphore is left undisposed: a read still waiting on it then gets ObjectDisposedException from the check above
            await this.readLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if(!this.disposed)
                {
                    this.disposed = true;
                    this.ReturnLastDecodedToPool();
                    await this.reader.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                this.readLock.Release();
            }
        }

        /// <summary>
        /// Decodes every column of a row group, unless it is the row group the last read decoded
        /// </summary>
        /// <param name="rowGroupIndex">Row group's index</param>
        /// <returns>The row group's days and column values</returns>
        private async Task<DecodedRowGroup> GetDecodedRowGroupAsync(int rowGroupIndex)
        {
            if(this.lastDecodedRowGroup != null && this.lastDecodedRowGroup.RowGroupIndex == rowGroupIndex)
            {
                return this.lastDecodedRowGroup;
            }

            // dropped first, so a decode that fails leaves no row group to be taken for another
            this.ReturnLastDecodedToPool();
            ++this.RowGroupsDecoded;
            using(ParquetRowGroupReader rowGroupReader = this.reader.OpenRowGroupReader(rowGroupIndex))
            {
                int rowCount = (int)rowGroupReader.RowCount;
                DecodedRowGroup decodedRowGroup = new(rowGroupIndex, ArrayPool<DateOnly>.Shared.Rent(rowCount), new object[this.schema.Columns.Count]);
                try
                {
                    // cleared first: a rented array holds an earlier row group's days, which a short read would leave to pass the date check
                    decodedRowGroup.Days.AsSpan(0, rowCount).Clear();
                    await rowGroupReader.ReadAsync<DateOnly>(this.schema.DateField, decodedRowGroup.Days.AsMemory(0, rowCount)).ConfigureAwait(false);
                    for(int i = 0; i < decodedRowGroup.ColumnValues.Length; ++i)
                    {
                        decodedRowGroup.ColumnValues[i] = await this.schema.Columns[i].ReadValuesAsync(rowGroupReader).ConfigureAwait(false);
                    }
                }
                catch
                {
                    this.ReturnToPool(decodedRowGroup);
                    throw;
                }

                this.lastDecodedRowGroup = decodedRowGroup;
                return this.lastDecodedRowGroup;
            }
        }

        /// <summary>
        /// Gives the arrays of the row group the last read decoded back to the pool, as no read uses them once the lock is released
        /// </summary>
        private void ReturnLastDecodedToPool()
        {
            DecodedRowGroup dropped = this.lastDecodedRowGroup;
            this.lastDecodedRowGroup = null;
            if(dropped != null)
            {
                this.ReturnToPool(dropped);
            }
        }

        private void ReturnToPool(DecodedRowGroup rowGroup)
        {
            ArrayPool<DateOnly>.Shared.Return(rowGroup.Days);
            for(int i = 0; i < rowGroup.ColumnValues.Length; ++i)
            {
                if(rowGroup.ColumnValues[i] != null)
                {
                    this.schema.Columns[i].ReturnValues(rowGroup.ColumnValues[i]);
                }
            }
        }

        /// <summary>
        /// Creates the records of a run of rows of one symbol-day from a decoded row group
        /// </summary>
        /// <param name="rowGroup">Row group decoded</param>
        /// <param name="firstRow">First row of the run, within the row group</param>
        /// <param name="targetRecords">Records of the day being read</param>
        /// <param name="targetOffset">Index in <paramref name="targetRecords"/> the run's first row goes to</param>
        /// <param name="rowCount">Number of rows in the run</param>
        /// <param name="rawSymbol">Raw symbol the records carry</param>
        /// <param name="day">UTC day the rows must belong to</param>
        /// <exception cref="InvalidDataException">A row belongs to another day: the index does not match the rows</exception>
        private void FillRows(DecodedRowGroup rowGroup, int firstRow, TRecord[] targetRecords, int targetOffset, int rowCount, string rawSymbol, DateOnly day)
        {
            for(int i = firstRow; i < firstRow + rowCount; ++i)
            {
                if(rowGroup.Days[i] != day)
                {
                    throw new InvalidDataException(Invariant($"The index puts {rawSymbol} {day:yyyy-MM-dd} on a row of {rowGroup.Days[i]:yyyy-MM-dd}."));
                }

                targetRecords[targetOffset + i - firstRow] = this.schema.CreateRecord(rawSymbol);
            }

            IReadOnlyList<ArchiveColumn<TSource, TRecord>> columns = this.schema.Columns;
            for(int i = 0; i < columns.Count; ++i)
            {
                columns[i].Fill(rowGroup.ColumnValues[i], firstRow, targetRecords, targetOffset, rowCount);
            }
        }

        /// <summary>
        /// Gets the rows of the file's largest row group, from the row each starts at and the file's row count
        /// </summary>
        private static long LargestRowGroupRowCount(long[] rowGroupStarts, long rowCount)
        {
            long largest = 0;
            for(int i = 0; i < rowGroupStarts.Length; ++i)
            {
                long end = i + 1 < rowGroupStarts.Length ? rowGroupStarts[i + 1] : rowCount;
                largest = Math.Max(largest, end - rowGroupStarts[i]);
            }

            return largest;
        }

        /// <summary>
        /// A row group's rows as decoded, in arrays rented from the pool: each row's day, and each record column's values in the schema's column order
        /// </summary>
        private sealed record DecodedRowGroup(int RowGroupIndex, DateOnly[] Days, object[] ColumnValues);
    }
}
