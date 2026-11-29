using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;

using ZstdSharp;

namespace Databento.CSharpApiClient.Caching.Cache
{
    /// <summary>
    /// Reads and writes day files: one symbol's records of one UTC day as zstd-compressed DBN, which Databento's own tools read too, its
    /// metadata naming the dataset, schema, day and symbol. A file of no records is a day cached as empty and final. Legacy day files,
    /// a gzipped JSON array of Databento's JSON records, are read and never written.
    /// </summary>
    internal static class DayFile
    {
        /// <summary>
        /// The DBN version day files are written in
        /// </summary>
        public const byte DbnVersion = 3;

        /// <summary>
        /// The zstd level day files are written at, zstd's default
        /// </summary>
        private const int ZstdLevel = 3;

        /// <summary>
        /// Reads a day file's records, DBN or legacy JSON by its extension
        /// </summary>
        /// <param name="path">File path</param>
        /// <param name="format">The schema's day files</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The records, in the order they were written</returns>
        /// <exception cref="InvalidDataException">The file is not zstd-compressed DBN of the schema (or, for a legacy file, gzip holding a JSON array
        /// of the schema's records)</exception>
        /// <exception cref="System.Text.Json.JsonException">A legacy file's JSON is malformed</exception>
        /// <exception cref="IOException">The file cannot be read</exception>
        public static async Task<TRecord[]> ReadAsync<TSource, TRecord>(string path, DayFileFormat<TSource, TRecord> format, CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, useAsync: true);
            await using(file.ConfigureAwait(false))
            {
                if(DayFileName.IsLegacy(path))
                {
                    return await ReadLegacyAsync(file, format, cancellationToken).ConfigureAwait(false);
                }

                DecompressionStream dbn = new(file, leaveOpen: true);
                await using(dbn.ConfigureAwait(false))
                {
                    try
                    {
                        return await ToArrayAsync(format.ReadDbn(dbn, cancellationToken), cancellationToken).ConfigureAwait(false);
                    }
                    catch(Exception ex) when(ex is ZstdException || ex is EndOfStreamException)
                    {
                        throw new InvalidDataException(Invariant($"{Path.GetFileName(path)} is no zstd-compressed DBN: {ex.Message}"), ex);
                    }
                }
            }
        }

        /// <summary>
        /// Writes a day file under a temporary name, then renames it into place, so a reader never sees half a file
        /// </summary>
        /// <param name="path">File path; its folder is created when missing</param>
        /// <param name="format">The schema's day files</param>
        /// <param name="dataset">Databento dataset, which the metadata names</param>
        /// <param name="symbol">Databento raw symbol of the records</param>
        /// <param name="day">UTC day of the records</param>
        /// <param name="records">The day's records, in Databento's order; empty for a day cached as empty</param>
        /// <param name="overwrite">Whether a file already there is replaced; when not, the file there is kept and this write dropped</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <param name="directoryCreated">Told the folder just created, before the file is; for tests</param>
        /// <returns><c>true</c> when the file now holds these records, <c>false</c> when a file already there was kept</returns>
        /// <exception cref="InvalidDataException">A record holds a value DBN cannot hold, as <see cref="DbnWriter"/> refuses it; no file is written</exception>
        /// <exception cref="ArgumentException">The dataset or symbol cannot be written in DBN metadata</exception>
        /// <exception cref="DirectoryNotFoundException">The folder was gone again on the retry: no compaction's doing</exception>
        public static async Task<bool> WriteAsync<TSource, TRecord>(string path, DayFileFormat<TSource, TRecord> format, string dataset, string symbol, DateTime day, IReadOnlyList<TRecord> records, bool overwrite, CancellationToken cancellationToken, Action<string> directoryCreated = null)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            DbnMetadata metadata = CreateCheckedMetadata(format, dataset, symbol, day, records);
            string temporaryPath = Invariant($"{path}.{Guid.NewGuid():N}.tmp");
            try
            {
                FileStream file = CreateTemporaryFile(temporaryPath, directoryCreated);
                await using(file.ConfigureAwait(false))
                {
                    await EncodeAsync(file, format, metadata, symbol, day, records, cancellationToken).ConfigureAwait(false);
                    file.Flush(flushToDisk: true);
                }

                try
                {
                    File.Move(temporaryPath, path, overwrite);
                    return true;
                }
                catch(IOException) when(!overwrite && File.Exists(path))
                {
                    return false;
                }
            }
            finally
            {
                if(Directory.Exists(Path.GetDirectoryName(temporaryPath)))
                {
                    File.Delete(temporaryPath);
                }
            }
        }

        /// <summary>
        /// Gets the size a day file of these records takes, written as <see cref="WriteAsync"/> writes it, without writing it
        /// </summary>
        /// <returns>The file's size in bytes</returns>
        /// <exception cref="InvalidDataException">A record holds a value DBN cannot hold</exception>
        public static async Task<long> MeasureAsync<TSource, TRecord>(DayFileFormat<TSource, TRecord> format, string dataset, string symbol, DateTime day, IReadOnlyList<TRecord> records, CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            DbnMetadata metadata = CreateCheckedMetadata(format, dataset, symbol, day, records);
            using(MemoryStream file = new())
            {
                await EncodeAsync(file, format, metadata, symbol, day, records, cancellationToken).ConfigureAwait(false);
                return file.Length;
            }
        }

        /// <summary>
        /// Encodes a day's records as the DBN a day file of them holds, uncompressed
        /// </summary>
        /// <returns>The DBN bytes, header and records</returns>
        /// <exception cref="InvalidDataException">A record holds a value DBN cannot hold</exception>
        /// <exception cref="ArgumentException">The dataset or symbol cannot be written in DBN metadata</exception>
        public static async Task<byte[]> EncodeDbnAsync<TSource, TRecord>(DayFileFormat<TSource, TRecord> format, string dataset, string symbol, DateTime day, IReadOnlyList<TRecord> records, CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            DbnMetadata metadata = CreateCheckedMetadata(format, dataset, symbol, day, records);
            using(MemoryStream dbn = new())
            {
                try
                {
                    await format.WriteDbn(dbn, metadata, ToAsyncEnumerable(records), cancellationToken).ConfigureAwait(false);
                }
                catch(ArgumentException ex)
                {
                    throw new InvalidDataException(Invariant($"A record of {symbol} {day:yyyy-MM-dd} cannot be written as DBN: {ex.Message}"), ex);
                }

                return dbn.ToArray();
            }
        }

        /// <summary>
        /// Gets the metadata of a day file: its dataset, schema and day, its symbol, and that symbol's mapping from each instrument id of
        /// its records over the day, which a reader maps the records' symbol from
        /// </summary>
        internal static DbnMetadata CreateMetadata<TRecord>(DbnSchema schema, string dataset, string symbol, DateTime day, IReadOnlyList<TRecord> records)
            where TRecord : IRecord
        {
            ArgumentException.ThrowIfNullOrEmpty(symbol);

            DateTime start = DateTime.SpecifyKind(day.Date, DateTimeKind.Utc);
            uint startDate = ToDate(start);
            uint endDate = ToDate(start.AddDays(1));
            return new DbnMetadata
            {
                Version = DbnVersion,
                Dataset = dataset,
                Schema = schema,
                Start = new DateTimeOffset(start),
                End = new DateTimeOffset(start.AddDays(1)),
                STypeIn = DbnSType.RawSymbol,
                STypeOut = DbnSType.InstrumentId,
                Symbols = new List<string> { symbol },
                Mappings = new List<DbnSymbolMapping>
                {
                    new()
                    {
                        RawSymbol = symbol,
                        Intervals = records.Select(record => record.InstrumentId).Distinct().Order().Select(instrumentId => new DbnMappingInterval
                        {
                            StartDate = startDate,
                            EndDate = endDate,
                            Symbol = instrumentId.ToString(CultureInfo.InvariantCulture),
                        }).ToList(),
                    },
                },
            };
        }

        /// <summary>
        /// Creates the folder, then the temporary file in it. A compaction deletes a day folder it emptied, so the folder may be gone
        /// between the two: it is created once more. Once the temporary file is in it, the folder is never empty, so no compaction deletes it.
        /// </summary>
        private static FileStream CreateTemporaryFile(string temporaryPath, Action<string> directoryCreated)
        {
            string directory = Path.GetDirectoryName(temporaryPath);
            for(int attempt = 1; ; ++attempt)
            {
                Directory.CreateDirectory(directory);
                directoryCreated?.Invoke(directory);
                try
                {
                    return new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true);
                }
                catch(DirectoryNotFoundException) when(attempt == 1)
                {
                    // deleted by a compaction just after it was created
                }
            }
        }

        /// <summary>
        /// Gets a day file's metadata, checked on its own, so the writer's refusal of a record can only be a record's
        /// </summary>
        /// <exception cref="ArgumentException">The dataset or symbol cannot be written in DBN metadata</exception>
        private static DbnMetadata CreateCheckedMetadata<TSource, TRecord>(DayFileFormat<TSource, TRecord> format, string dataset, string symbol, DateTime day, IReadOnlyList<TRecord> records)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            ArgumentNullException.ThrowIfNull(records);

            DbnMetadata metadata = CreateMetadata(format.DbnSchema, dataset, symbol, day, records);
            using(BinaryWriter check = new(Stream.Null))
            {
                metadata.WriteToBinaryWriter(check);
            }

            return metadata;
        }

        /// <summary>
        /// Writes the records as zstd-compressed DBN into a stream, left open
        /// </summary>
        private static async Task EncodeAsync<TSource, TRecord>(Stream file, DayFileFormat<TSource, TRecord> format, DbnMetadata metadata, string symbol, DateTime day, IReadOnlyList<TRecord> records, CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            CompressionStream dbn = new(file, ZstdLevel, leaveOpen: true);
            await using(dbn.ConfigureAwait(false))
            {
                try
                {
                    await format.WriteDbn(dbn, metadata, ToAsyncEnumerable(records), cancellationToken).ConfigureAwait(false);
                }
                catch(ArgumentException ex)
                {
                    throw new InvalidDataException(Invariant($"A record of {symbol} {day:yyyy-MM-dd} cannot be written as DBN: {ex.Message}"), ex);
                }
            }
        }

        private static uint ToDate(DateTime day)
        {
            return (uint)(day.Year * 10000 + day.Month * 100 + day.Day);
        }

        private static async Task<TRecord[]> ReadLegacyAsync<TSource, TRecord>(FileStream file, DayFileFormat<TSource, TRecord> format, CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            GZipStream gzip = new(file, CompressionMode.Decompress, leaveOpen: true);
            await using(gzip.ConfigureAwait(false))
            {
                // read one record at a time as it is decompressed, never the whole day at once
                JsonArrayStartStream json = new(gzip);
                await using(json.ConfigureAwait(false))
                {
                    return await ToArrayAsync(format.ReadJsonAsync(json, cancellationToken), cancellationToken).ConfigureAwait(false);
                }
            }
        }

        private static async Task<TRecord[]> ToArrayAsync<TRecord>(IAsyncEnumerable<TRecord> records, CancellationToken cancellationToken)
        {
            List<TRecord> read = new();
            await foreach(TRecord record in records.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                read.Add(record);
            }

            return read.ToArray();
        }

        private static async IAsyncEnumerable<TRecord> ToAsyncEnumerable<TRecord>(IReadOnlyList<TRecord> records, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach(TRecord record in records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return record;
            }

            await Task.CompletedTask.ConfigureAwait(false);
        }
    }
}
