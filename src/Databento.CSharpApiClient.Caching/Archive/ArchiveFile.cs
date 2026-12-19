using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive.Columns;
using Databento.CSharpApiClient.Caching.Archive.Schemas;
using Databento.CSharpApiClient.DataModel;

using Parquet;

namespace Databento.CSharpApiClient.Caching.Archive
{
    /// <summary>
    /// Writes and opens archive files. A file holds the symbol-days of one dataset, schema, group and month as Parquet rows in symbol then day order,
    /// with the <see cref="ArchiveIndex"/> in the file's metadata.
    /// </summary>
    internal static class ArchiveFile
    {
        /// <summary>
        /// Rows per row group. A read of one symbol-day decodes the row groups its rows sit in, unless the read before it decoded them, so this bounds that work.
        /// Fewer, larger row groups keep a smaller footer in memory while the file is open: 8,192 rows keep half the footer 4,096 do, and on the benchmark's options a read of a day read before took
        /// 1.6 ms instead of 1.0 to 1.2 ms.
        /// </summary>
        public const int DefaultRowGroupSize = 8192;

        /// <summary>
        /// Heap an open file keeps for each column of each row group, its footer entry as Parquet.Net parses it, as measured on months of options
        /// </summary>
        public const int BytesPerColumnChunk = 700;

        /// <summary>
        /// Heap an open file's index keeps for each symbol-day it lists, as measured on months of options
        /// </summary>
        public const int BytesPerIndexedDay = 300;

        /// <summary>
        /// Heap the row group an open file's last read decoded keeps for each row, about what a decode of cbbo rows rents
        /// </summary>
        public const int BytesPerDecodedRow = 160;

        /// <summary>
        /// Zstd at its default level.
        /// </summary>
        private static readonly ParquetOptions WriterOptions = new()
        {
            CompressionMethod = CompressionMethod.Zstd,
            CompressionLevel = CompressionLevel.Optimal,
        };

        private static readonly ParquetOptions ReaderOptions = new()
        {
            UseDateOnlyTypeForDates = true,
        };

        /// <summary>
        /// Writes the symbol-days as an archive file
        /// </summary>
        /// <typeparam name="TSource">Record interface, which the JSON and DBN records both implement</typeparam>
        /// <typeparam name="TRecord">Record type a read returns</typeparam>
        /// <param name="parquetStream">Writable, seekable stream; left open</param>
        /// <param name="schema">Archive schema of the Databento schema</param>
        /// <param name="identity">Version being written</param>
        /// <param name="symbolDays">Symbol-days, any order; each of the identity's group and month, none twice</param>
        /// <param name="rowGroupSize">Rows per row group</param>
        /// <returns>The index written into the file</returns>
        public static async Task<ArchiveIndex> WriteAsync<TSource, TRecord>(
            Stream parquetStream,
            ArchiveRecordSchema<TSource, TRecord> schema,
            ArchiveFileIdentity identity,
            IEnumerable<ArchiveSymbolDay<TSource>> symbolDays,
            int rowGroupSize = DefaultRowGroupSize)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            ArgumentNullException.ThrowIfNull(parquetStream);
            ArgumentNullException.ThrowIfNull(schema);
            ArgumentNullException.ThrowIfNull(identity);
            ArgumentNullException.ThrowIfNull(symbolDays);
            ThrowIfBadRowGroupSize(rowGroupSize);

            // every symbol-day is checked before a byte is written
            Dictionary<SymbolDayKey, ArchiveSymbolDay<TSource>> symbolDaysByDay = new();
            foreach(ArchiveSymbolDay<TSource> symbolDay in symbolDays)
            {
                ValidateSymbolDay(schema, identity, symbolDay, nameof(symbolDays));
                if(!symbolDaysByDay.TryAdd(new SymbolDayKey(symbolDay.Symbol, symbolDay.Date.Day), symbolDay))
                {
                    throw new ArgumentException(Invariant($"{symbolDay.Symbol} {symbolDay.Date:yyyy-MM-dd} is given twice."), nameof(symbolDays));
                }
            }

            IEnumerable<ArchiveSymbolDay<TSource>> inIndexOrder = symbolDaysByDay.Values
                .OrderBy(symbolDay => symbolDay.Symbol, StringComparer.Ordinal)
                .ThenBy(symbolDay => symbolDay.Date);

            return await WriteInOrderAsync(parquetStream, schema, identity, ToAsyncEnumerable(inIndexOrder), rowGroupSize).ConfigureAwait(false);
        }

        /// <summary>
        /// Writes symbol-days that arrive in index order, raw symbol (ordinal) then day, holding one symbol-day and one row group in memory at a time,
        /// so a month too large to load at once can be written. A symbol-day out of order fails the write.
        /// </summary>
        /// <typeparam name="TSource">Record interface, which the JSON and DBN records both implement</typeparam>
        /// <typeparam name="TRecord">Record type a read returns</typeparam>
        /// <param name="parquetStream">Writable, seekable stream; left open, holding a partial file if the write fails</param>
        /// <param name="schema">Archive schema of the Databento schema</param>
        /// <param name="identity">Version being written</param>
        /// <param name="symbolDays">Symbol-days in index order; each of the identity's group and month</param>
        /// <param name="rowGroupSize">Rows per row group</param>
        /// <returns>The index written into the file</returns>
        public static async Task<ArchiveIndex> WriteInOrderAsync<TSource, TRecord>(
            Stream parquetStream,
            ArchiveRecordSchema<TSource, TRecord> schema,
            ArchiveFileIdentity identity,
            IAsyncEnumerable<ArchiveSymbolDay<TSource>> symbolDays,
            int rowGroupSize = DefaultRowGroupSize)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            ArgumentNullException.ThrowIfNull(parquetStream);
            ArgumentNullException.ThrowIfNull(schema);
            ArgumentNullException.ThrowIfNull(identity);
            ArgumentNullException.ThrowIfNull(symbolDays);
            ThrowIfBadRowGroupSize(rowGroupSize);

            ArchiveIndex index = null;
            await WriteRowsAsync(parquetStream, schema, symbolDays, rowGroupSize, WriterOptions, false, symbolDay => ValidateSymbolDay(schema, identity, symbolDay, nameof(symbolDays)), entries =>
            {
                index = new ArchiveIndex(identity, entries);
                return new Dictionary<string, string>
                {
                    [ArchiveIndex.MetadataKey] = index.ToJson(),
                };
            }).ConfigureAwait(false);

            return index;
        }

        /// <summary>
        /// Writes symbol-days that arrive in index order as plain Parquet, the archive's columns with no archive index, for readers other than this package. A symbol-day can come in
        /// consecutive parts, such as an order-book day's slices; memory holds one part and one row group at a time, and a symbol-day out of order fails the write.
        /// </summary>
        /// <typeparam name="TSource">Record interface, which the JSON and DBN records both implement</typeparam>
        /// <typeparam name="TRecord">Record type a read returns</typeparam>
        /// <param name="parquetStream">Writable, seekable stream; left open, holding a partial file if the write fails</param>
        /// <param name="schema">Archive schema of the Databento schema</param>
        /// <param name="symbolDays">Symbol-days in index order, raw symbol (ordinal) then day, each whole or in consecutive parts</param>
        /// <param name="settings">Rows per row group and the columns' compression</param>
        /// <returns>The number of rows written</returns>
        public static async Task<long> WritePlainAsync<TSource, TRecord>(
            Stream parquetStream,
            ArchiveRecordSchema<TSource, TRecord> schema,
            IAsyncEnumerable<ArchiveSymbolDay<TSource>> symbolDays,
            ExportParquetSettings settings)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            ArgumentNullException.ThrowIfNull(parquetStream);
            ArgumentNullException.ThrowIfNull(schema);
            ArgumentNullException.ThrowIfNull(symbolDays);
            ArgumentNullException.ThrowIfNull(settings);
            ThrowIfBadRowGroupSize(settings.RowGroupSize);

            long rowsWritten = 0;
            await WriteRowsAsync(
                parquetStream,
                schema,
                symbolDays,
                settings.RowGroupSize,
                settings.ToParquetOptions(),
                true,
                symbolDay => ValidateRecordTypes(schema, symbolDay, nameof(symbolDays), null),
                entries =>
                {
                    rowsWritten = entries.Sum(entry => (long)entry.RecordCount);
                    return null;
                }).ConfigureAwait(false);

            return rowsWritten;
        }

        /// <summary>
        /// Opens an archive file on disk. The file can be deleted while it is open, so retiring an old version never waits for its readers.
        /// A file whose name is not the version its index describes is refused.
        /// </summary>
        /// <typeparam name="TSource">Record interface</typeparam>
        /// <typeparam name="TRecord">Record type a read returns</typeparam>
        /// <param name="path">File path</param>
        /// <param name="schema">Archive schema of the Databento schema</param>
        /// <returns>The reader, which owns the file handle</returns>
        /// <exception cref="InvalidDataException">The file is not an archive of this schema, its index does not match its rows, or its name is not its index's version</exception>
        public static async Task<ArchiveFileReader<TSource, TRecord>> OpenAsync<TSource, TRecord>(string path, ArchiveRecordSchema<TSource, TRecord> schema)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            ArgumentException.ThrowIfNullOrEmpty(path);

            // a reader is kept open between reads, so it lets a compaction retire the file
            FileStream parquetFileStream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            try
            {
                ArchiveFileReader<TSource, TRecord> reader = await OpenCoreAsync(parquetFileStream, schema, leaveStreamOpen: false).ConfigureAwait(false);

                // the name says which dataset, schema, group and month the file is, so a file renamed or copied elsewhere is refused
                string fileName = Path.GetFileName(path);
                if(!string.Equals(fileName, reader.Index.Identity.FileName, StringComparison.Ordinal))
                {
                    await reader.DisposeAsync().ConfigureAwait(false);
                    throw new InvalidDataException(Invariant($"The file {fileName} holds the version {reader.Index.Identity.FileName}."));
                }

                return reader;
            }
            catch
            {
                await parquetFileStream.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>
        /// Opens an archive file from a stream
        /// </summary>
        /// <typeparam name="TSource">Record interface</typeparam>
        /// <typeparam name="TRecord">Record type a read returns</typeparam>
        /// <param name="parquetStream">Readable, seekable stream; left open</param>
        /// <param name="schema">Archive schema of the Databento schema</param>
        /// <returns>The reader</returns>
        /// <exception cref="InvalidDataException">The stream is not an archive of this schema, or its index does not match its rows</exception>
        public static Task<ArchiveFileReader<TSource, TRecord>> OpenAsync<TSource, TRecord>(Stream parquetStream, ArchiveRecordSchema<TSource, TRecord> schema)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            ArgumentNullException.ThrowIfNull(parquetStream);

            return OpenCoreAsync(parquetStream, schema, leaveStreamOpen: true);
        }

        /// <summary>
        /// Writes one row group: each row's raw symbol, UTC day and record columns
        /// </summary>
        /// <param name="writer">File being written</param>
        /// <param name="schema">Archive schema of the Databento schema</param>
        /// <param name="rawSymbols">Each row's raw symbol</param>
        /// <param name="days">Each row's UTC day</param>
        /// <param name="records">Each row's record</param>
        internal static async Task WriteRowGroupAsync<TSource, TRecord>(
            ParquetWriter writer,
            ArchiveRecordSchema<TSource, TRecord> schema,
            string[] rawSymbols,
            DateOnly[] days,
            IReadOnlyList<TSource> records)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            using(ParquetRowGroupWriter rowGroup = writer.CreateRowGroup())
            {
                await rowGroup.WriteAsync(schema.RawSymbolField, rawSymbols).ConfigureAwait(false);
                await rowGroup.WriteAsync<DateOnly>(schema.DateField, days).ConfigureAwait(false);

                foreach(ArchiveColumn<TSource, TRecord> column in schema.Columns)
                {
                    await column.WriteAsync(rowGroup, records).ConfigureAwait(false);
                }
            }
        }

        private static void ThrowIfBadRowGroupSize(int rowGroupSize)
        {
            if(rowGroupSize < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(rowGroupSize), rowGroupSize, "A row group holds at least one row.");
            }
        }

        private static void ValidateSymbolDay<TSource, TRecord>(ArchiveRecordSchema<TSource, TRecord> schema, ArchiveFileIdentity identity, ArchiveSymbolDay<TSource> symbolDay, string paramName)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            if(symbolDay == null)
            {
                throw new ArgumentException("A symbol-day is missing.", paramName);
            }

            if(!string.Equals(ArchiveGroup.Of(identity.Dataset, symbolDay.Symbol), identity.Group, StringComparison.Ordinal))
            {
                throw new ArgumentException(Invariant($"{symbolDay.Symbol} is not of group {identity.Group}."), paramName);
            }

            if(symbolDay.Date.Year != identity.Year || symbolDay.Date.Month != identity.Month)
            {
                throw new ArgumentException(Invariant($"{symbolDay.Symbol} {symbolDay.Date:yyyy-MM-dd} is not in {identity.Year}-{identity.Month:00}."), paramName);
            }

            ValidateRecordTypes(schema, symbolDay, paramName, identity.Schema);
        }

        private static void ValidateRecordTypes<TSource, TRecord>(ArchiveRecordSchema<TSource, TRecord> schema, ArchiveSymbolDay<TSource> symbolDay, string paramName, string schemaName)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            if(symbolDay == null)
            {
                throw new ArgumentException("A symbol-day is missing.", paramName);
            }

            foreach(TSource record in symbolDay.Records)
            {
                if(record.RecordType != schema.RecordType)
                {
                    throw new InvalidDataException(Invariant($"{symbolDay.Symbol} {symbolDay.Date:yyyy-MM-dd} has a record of type {record.RecordType}, ")
                        + Invariant($"where {schemaName ?? "the schema"} holds {schema.RecordType}."));
                }
            }
        }

        /// <summary>
        /// Writes symbol-days that arrive in index order as rows, one row group at a time, then the footer's key-value metadata
        /// </summary>
        /// <param name="parquetStream">Writable, seekable stream; left open</param>
        /// <param name="schema">Archive schema of the Databento schema</param>
        /// <param name="symbolDays">Symbol-days in index order</param>
        /// <param name="rowGroupSize">Rows per row group</param>
        /// <param name="options">The writer's options</param>
        /// <param name="takesParts">Whether a symbol-day can come in consecutive parts, its index entry then counting the records of them all</param>
        /// <param name="validate">Checks each symbol-day before its rows are written</param>
        /// <param name="createMetadata">Gives the footer's key-value metadata from the symbol-days written, or <c>null</c> for none</param>
        private static async Task WriteRowsAsync<TSource, TRecord>(
            Stream parquetStream,
            ArchiveRecordSchema<TSource, TRecord> schema,
            IAsyncEnumerable<ArchiveSymbolDay<TSource>> symbolDays,
            int rowGroupSize,
            ParquetOptions options,
            bool takesParts,
            Action<ArchiveSymbolDay<TSource>> validate,
            Func<List<ArchiveIndexEntry>, Dictionary<string, string>> createMetadata)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            List<ArchiveIndexEntry> entries = new();
            ParquetWriter writer = await ParquetWriter.CreateAsync(schema.ParquetSchema, parquetStream, options, false).ConfigureAwait(false);
            await using(writer.ConfigureAwait(false))
            {
                // rows go in the index's order, which is what makes its first rows true
                RowGroupBuffer<TSource> rowGroupBuffer = new(rowGroupSize);
                ArchiveSymbolDay<TSource> previous = null;
                await foreach(ArchiveSymbolDay<TSource> symbolDay in symbolDays.ConfigureAwait(false))
                {
                    validate(symbolDay);
                    bool isPart = takesParts && previous != null && IsSame(symbolDay, previous);
                    if(previous != null && !isPart && !IsAfter(symbolDay, previous))
                    {
                        throw new ArgumentException(
                            Invariant($"{symbolDay.Symbol} {symbolDay.Date:yyyy-MM-dd} comes after {previous.Symbol} {previous.Date:yyyy-MM-dd}, out of index order."),
                            nameof(symbolDays));
                    }

                    DateOnly day = DateOnly.FromDateTime(symbolDay.Date);
                    foreach(TSource record in symbolDay.Records)
                    {
                        rowGroupBuffer.Add(symbolDay.Symbol, day, record);
                        if(rowGroupBuffer.IsFull)
                        {
                            await rowGroupBuffer.FlushAsync(writer, schema).ConfigureAwait(false);
                        }
                    }

                    if(isPart)
                    {
                        ArchiveIndexEntry last = entries[^1];
                        entries[^1] = new ArchiveIndexEntry(last.Symbol, last.Day, last.RecordCount + symbolDay.Records.Length);
                    }
                    else
                    {
                        entries.Add(new ArchiveIndexEntry(symbolDay.Symbol, symbolDay.Date.Day, symbolDay.Records.Length));
                    }

                    previous = symbolDay;
                }

                await rowGroupBuffer.FlushAsync(writer, schema).ConfigureAwait(false);

                // the metadata goes into the footer, which the writer puts down when it is disposed
                Dictionary<string, string> metadata = createMetadata(entries);
                if(metadata != null)
                {
                    writer.CustomMetadata = metadata;
                }
            }
        }

        private static bool IsSame<TSource>(ArchiveSymbolDay<TSource> symbolDay, ArchiveSymbolDay<TSource> previous)
            where TSource : class, IRecord
        {
            return string.Equals(symbolDay.Symbol, previous.Symbol, StringComparison.Ordinal) && symbolDay.Date == previous.Date;
        }

        private static async IAsyncEnumerable<T> ToAsyncEnumerable<T>(IEnumerable<T> items)
        {
            foreach(T item in items)
            {
                yield return item;
            }

            await Task.CompletedTask.ConfigureAwait(false);
        }

        /// <summary>
        /// Whether a symbol-day comes after another in index order: raw symbol (ordinal), then day
        /// </summary>
        private static bool IsAfter<TSource>(ArchiveSymbolDay<TSource> symbolDay, ArchiveSymbolDay<TSource> previous)
            where TSource : class, IRecord
        {
            int bySymbol = string.CompareOrdinal(symbolDay.Symbol, previous.Symbol);
            return bySymbol > 0 || (bySymbol == 0 && symbolDay.Date > previous.Date);
        }

        private static async Task<ArchiveFileReader<TSource, TRecord>> OpenCoreAsync<TSource, TRecord>(Stream parquetStream, ArchiveRecordSchema<TSource, TRecord> schema, bool leaveStreamOpen)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            ArgumentNullException.ThrowIfNull(schema);

            ParquetReader reader;
            try
            {
                reader = await ParquetReader.CreateAsync(parquetStream, ReaderOptions, leaveStreamOpen).ConfigureAwait(false);
            }
            catch(Exception ex) when(ex is not OperationCanceledException)
            {
                // Parquet.Net reports bytes that are not Parquet as a plain IOException, so the type cannot tell them from a disk
                // failure; the stream is already open, so a failure here is the file's contents either way
                throw new InvalidDataException(Invariant($"Cannot be read as a Parquet file: {ex.Message}"), ex);
            }

            try
            {
                if(reader.CustomMetadata == null || !reader.CustomMetadata.TryGetValue(ArchiveIndex.MetadataKey, out string indexJson))
                {
                    throw new InvalidDataException("The Parquet file carries no archive index.");
                }

                ArchiveIndex index = ArchiveIndex.FromJson(indexJson);

                if(!reader.Schema.Equals(schema.ParquetSchema))
                {
                    string differences = reader.Schema.GetNotEqualsMessage(schema.ParquetSchema, "file", "schema");
                    throw new InvalidDataException(Invariant($"The file's columns are not those of {index.Identity.Schema}: {differences}"));
                }

                long[] rowGroupStarts = new long[reader.RowGroupCount];
                long rowCount = 0;
                for(int rowGroup = 0; rowGroup < reader.RowGroupCount; ++rowGroup)
                {
                    rowGroupStarts[rowGroup] = rowCount;
                    using(ParquetRowGroupReader rowGroupReader = reader.OpenRowGroupReader(rowGroup))
                    {
                        rowCount += rowGroupReader.RowCount;
                    }
                }

                if(rowCount != index.RowCount)
                {
                    throw new InvalidDataException(Invariant($"The file holds {rowCount} rows, but its index lists {index.RowCount}."));
                }

                return new ArchiveFileReader<TSource, TRecord>(reader, schema, index, rowGroupStarts);
            }
            catch
            {
                await reader.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>
        /// The rows of the row group being filled
        /// </summary>
        private sealed class RowGroupBuffer<TSource>
            where TSource : class, IRecord
        {
            private readonly int capacity;

            private readonly List<string> rawSymbols;

            private readonly List<DateOnly> days;

            private readonly List<TSource> records;

            public RowGroupBuffer(int capacity)
            {
                this.capacity = capacity;
                this.rawSymbols = new List<string>(capacity);
                this.days = new List<DateOnly>(capacity);
                this.records = new List<TSource>(capacity);
            }

            public bool IsFull => this.records.Count >= this.capacity;

            public void Add(string rawSymbol, DateOnly day, TSource record)
            {
                this.rawSymbols.Add(rawSymbol);
                this.days.Add(day);
                this.records.Add(record);
            }

            public async Task FlushAsync<TRecord>(ParquetWriter writer, ArchiveRecordSchema<TSource, TRecord> schema)
                where TRecord : class, TSource
            {
                if(this.records.Count == 0)
                {
                    return;
                }

                await WriteRowGroupAsync(writer, schema, this.rawSymbols.ToArray(), this.days.ToArray(), this.records).ConfigureAwait(false);

                this.rawSymbols.Clear();
                this.days.Clear();
                this.records.Clear();
            }
        }
    }
}
