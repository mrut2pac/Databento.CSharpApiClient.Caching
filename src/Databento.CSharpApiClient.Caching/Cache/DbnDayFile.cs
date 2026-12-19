// Ignore Spelling: Mbo Mbp dbnday

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Archive.DbnPack;
using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;

namespace Databento.CSharpApiClient.Caching.Cache
{
    /// <summary>
    /// Reads and writes the day files of the order-book schemas, <c>mbo</c>, <c>mbp-1</c> and <c>mbp-10</c>, whose days run to gigabytes of DBN: each a one-day <c>DBNPK02</c> pack
    /// (see <see cref="DbnPackFile"/>) of the day's header block and a block per 15-minute slice with records, the blocks compaction encodes for the day at its default settings.
    /// A day is written slice by slice from a stream of records and read whole, by range, or a slice at a time, so neither holds the whole day's DBN in memory.
    /// The pack's metadata names the dataset, schema, symbol and day.
    /// </summary>
    internal static class DbnDayFile
    {
        /// <summary>
        /// Extension of an order-book day file
        /// </summary>
        public const string Extension = ".dbnday";

        /// <summary>
        /// The order a one-day pack names, which a pack of one symbol-day holds either way
        /// </summary>
        private const DbnPackOrder Order = DbnPackOrder.BySymbolThenDay;

        /// <summary>
        /// Tells whether a schema's day files are <see cref="DbnDayFile"/>s: the order-book schemas', <c>mbo</c>, <c>mbp-1</c> and <c>mbp-10</c>
        /// </summary>
        public static bool IsUsedFor(string schema)
        {
            return schema == Schema.Mbo || schema == Schema.Mbp1 || schema == Schema.Mbp10;
        }

        /// <summary>
        /// Tells whether a path names an order-book day file, by its <c>.dbnday</c> extension
        /// </summary>
        public static bool IsDbnDayFilePath(string path)
        {
            ArgumentNullException.ThrowIfNull(path);
            return path.EndsWith(Extension, StringComparison.Ordinal);
        }

        /// <summary>
        /// Writes a day file from a stream of records, under a temporary name, then renames it into place, so a reader never sees half a file. Each slice's block is written once a record
        /// of a later slice arrives, into a scratch file beside the temporary file; once the records end, the temporary file gets the header, which names every instrument id of the day,
        /// then the slices copied from the scratch file, the index and the trailer. Memory holds about one slice's records, whatever the day's size.
        /// </summary>
        /// <param name="path">File path; its folder is created when missing</param>
        /// <param name="format">The schema's day files</param>
        /// <param name="dataset">Databento dataset, which the metadata names</param>
        /// <param name="symbol">Databento raw symbol of the records</param>
        /// <param name="day">UTC day of the records</param>
        /// <param name="records">The day's records, in Databento's order; none for a day cached as empty</param>
        /// <param name="overwrite">Whether a file already there is replaced; when not, the file there is kept and this write dropped</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <param name="onDirectoryCreated">Told the folder just created, before the file is; for tests</param>
        /// <returns><c>true</c> when the file now holds these records, <c>false</c> when a file already there was kept</returns>
        /// <exception cref="InvalidDataException">A record holds a value DBN cannot hold; no file is left, though the day folder, created before the records are encoded, may be</exception>
        /// <exception cref="ArgumentException">The dataset or symbol cannot be written in DBN metadata</exception>
        public static Task<bool> WriteAsync<TSource, TRecord>(
            string path,
            DayFileFormat<TSource, TRecord> format,
            string dataset,
            string symbol,
            DateTime day,
            IAsyncEnumerable<TRecord> records,
            bool overwrite,
            CancellationToken cancellationToken,
            Action<string> onDirectoryCreated = null)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            ArgumentNullException.ThrowIfNull(format);
            ArgumentNullException.ThrowIfNull(records);
            DbnMetadata sliceMetadata = DayFile.CreateCheckedMetadata(format, dataset, symbol, day, Array.Empty<TRecord>());
            return DayFile.WriteFileAsync(
                path,
                overwrite,
                async (temporaryFileStream, temporaryPath) =>
                {
                    FileStream scratchStream = new(
                        temporaryPath + ".slices" + ArchiveFileName.TemporaryFileExtension,
                        FileMode.CreateNew,
                        FileAccess.ReadWrite,
                        FileShare.None,
                        4096,
                        FileOptions.Asynchronous | FileOptions.DeleteOnClose);
                    await using(scratchStream.ConfigureAwait(false))
                    {
                        await WriteToAsync(temporaryFileStream, scratchStream, format, sliceMetadata, dataset, symbol, day, records, cancellationToken).ConfigureAwait(false);
                    }
                },
                onDirectoryCreated);
        }

        /// <summary>
        /// Gets the size a day file of these records takes, written as <see cref="WriteAsync"/> writes it, without writing it
        /// </summary>
        /// <returns>The file's size in bytes</returns>
        /// <exception cref="InvalidDataException">A record holds a value DBN cannot hold</exception>
        /// <exception cref="ArgumentException">The dataset or symbol cannot be written in DBN metadata</exception>
        public static async Task<long> MeasureAsync<TSource, TRecord>(
            DayFileFormat<TSource, TRecord> format,
            string dataset,
            string symbol,
            DateTime day,
            IAsyncEnumerable<TRecord> records,
            CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            ArgumentNullException.ThrowIfNull(format);
            ArgumentNullException.ThrowIfNull(records);
            DbnMetadata sliceMetadata = DayFile.CreateCheckedMetadata(format, dataset, symbol, day, Array.Empty<TRecord>());
            using(LengthCountingStream scratchStream = new())
            {
                return await WriteToAsync(null, scratchStream, format, sliceMetadata, dataset, symbol, day, records, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Reads a day file's records, whole or those of the slices a range covers
        /// </summary>
        /// <param name="path">File path</param>
        /// <param name="format">The schema's day files</param>
        /// <param name="range">The time range wanted, or <c>null</c> for the whole day; for a range, the records of the slices it covers, every record of the range among them</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <param name="clock">The clock the waits go by while another handle holds the file (<see cref="HeldFileRetry"/>); <c>null</c> for the system's</param>
        /// <param name="maxSliceDecodesPerRead">How many slices are decoded at once, or <c>null</c> for <see cref="CachedDatabentoClientOptions.DefaultMaxSliceDecodesPerRead"/></param>
        /// <returns>The records, in the order they were written</returns>
        /// <exception cref="InvalidDataException">The file is no order-book day file of the schema</exception>
        /// <exception cref="IOException">The file cannot be read, or another handle still holds it after the last try</exception>
        public static Task<TRecord[]> ReadAsync<TSource, TRecord>(
            string path,
            DayFileFormat<TSource, TRecord> format,
            ArchiveTimeRange? range,
            CancellationToken cancellationToken,
            TimeProvider clock = null,
            int? maxSliceDecodesPerRead = null)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            ArgumentNullException.ThrowIfNull(format);
            int maxSliceDecodes = maxSliceDecodesPerRead ?? CachedDatabentoClientOptions.DefaultMaxSliceDecodesPerRead;
            return HeldFileRetry.RunAsync(() => ReadOnceAsync(path, format, range, maxSliceDecodes, cancellationToken), clock, cancellationToken);
        }

        /// <summary>
        /// Reads a day file's records a slice at a time, each slice read and decoded only once the one before has been handed out, so a read of a whole day holds one slice at once
        /// </summary>
        /// <param name="path">File path</param>
        /// <param name="format">The schema's day files</param>
        /// <param name="range">The time range wanted, or <c>null</c> for the whole day, as <see cref="ReadAsync"/> takes it</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>Each slice's records, in order, none empty</returns>
        /// <exception cref="InvalidDataException">The file is no order-book day file of the schema</exception>
        public static async IAsyncEnumerable<TRecord[]> ReadSlicesAsync<TSource, TRecord>(
            string path,
            DayFileFormat<TSource, TRecord> format,
            ArchiveTimeRange? range,
            [EnumeratorCancellation] CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            ArgumentNullException.ThrowIfNull(format);
            using(DbnPackReader reader = await HeldFileRetry.RunAsync(() => DbnPackReader.OpenAsync(path, cancellationToken), null, cancellationToken).ConfigureAwait(false))
            {
                (string symbol, DateTime date) = ReadSymbolDay(path, reader.Index, format);
                await foreach(TRecord[] records in DbnPackArchiveReader<TSource, TRecord>.ReadSliceRecordsAsync(reader, format, symbol, date, range, cancellationToken)
                    .ConfigureAwait(false))
                {
                    yield return records;
                }
            }
        }

        /// <summary>
        /// Opens a day file for a read a slice at a time, checking its index first: the file stays open until the slices returned are disposed
        /// </summary>
        /// <param name="path">File path</param>
        /// <param name="format">The schema's day files</param>
        /// <param name="range">The time range wanted, or <c>null</c> for the whole day, as <see cref="ReadAsync"/> takes it</param>
        /// <param name="clock">The clock the waits go by while another handle holds the file (<see cref="HeldFileRetry"/>); <c>null</c> for the system's</param>
        /// <param name="cancellationToken">Cancellation token, which the slices are read under too</param>
        /// <returns>The day's slices</returns>
        /// <exception cref="InvalidDataException">The file is no order-book day file of the schema</exception>
        /// <exception cref="IOException">The file cannot be read, or another handle still holds it after the last try</exception>
        public static async Task<CachedDaySlices<TRecord>> OpenSlicesAsync<TSource, TRecord>(
            string path,
            DayFileFormat<TSource, TRecord> format,
            ArchiveTimeRange? range,
            TimeProvider clock,
            CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            ArgumentNullException.ThrowIfNull(format);
            DbnPackReader reader = await HeldFileRetry.RunAsync(() => DbnPackReader.OpenAsync(path, cancellationToken), clock, cancellationToken).ConfigureAwait(false);
            try
            {
                (string symbol, DateTime date) = ReadSymbolDay(path, reader.Index, format);
                int recordCount = reader.Index.ListByOffset().First().Entry.RecordCount;
                IAsyncEnumerable<TRecord[]> slices = DbnPackArchiveReader<TSource, TRecord>.ReadSliceRecordsAsync(reader, format, symbol, date, range, cancellationToken);
                return new CachedDaySlices<TRecord>(
                    slices,
                    recordCount,
                    () =>
                    {
                        reader.Dispose();
                        return ValueTask.CompletedTask;
                    });
            }
            catch
            {
                reader.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Reads a day file's index alone, checking it is a day file of the schema, as a check of counts only does
        /// </summary>
        /// <returns>What is wrong, or <c>null</c> when the index is a day file's of the schema</returns>
        public static async Task<string> FindIndexProblemAsync<TSource, TRecord>(string path, DayFileFormat<TSource, TRecord> format, CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            ArgumentNullException.ThrowIfNull(format);
            try
            {
                using(DbnPackReader reader = await DbnPackReader.OpenAsync(path, cancellationToken).ConfigureAwait(false))
                {
                    ReadSymbolDay(path, reader.Index, format);
                    return null;
                }
            }
            catch(InvalidDataException ex)
            {
                return ex.Message;
            }
        }

        /// <summary>
        /// Gets the pack's metadata: what the file is, its dataset, schema, symbol and day
        /// </summary>
        internal static string ToMetadataJson(string dataset, string schema, string symbol, DateTime day)
        {
            using(MemoryStream jsonStream = new())
            {
                using(Utf8JsonWriter writer = new(jsonStream))
                {
                    writer.WriteStartObject();
                    writer.WriteString("kind", "day_file");
                    writer.WriteString("dataset", dataset);
                    writer.WriteString("schema", schema);
                    writer.WriteString("symbol", symbol);
                    writer.WriteString("date", day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                    writer.WriteEndObject();
                }

                return System.Text.Encoding.UTF8.GetString(jsonStream.ToArray());
            }
        }

        /// <summary>
        /// Reads a day file's records once, as <see cref="ReadAsync"/> does between its tries
        /// </summary>
        private static async Task<TRecord[]> ReadOnceAsync<TSource, TRecord>(
            string path,
            DayFileFormat<TSource, TRecord> format,
            ArchiveTimeRange? range,
            int maxSliceDecodesPerRead,
            CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            using(DbnPackReader reader = await DbnPackReader.OpenAsync(path, cancellationToken).ConfigureAwait(false))
            {
                (string symbol, DateTime date) = ReadSymbolDay(path, reader.Index, format);
                return await DbnPackArchiveReader<TSource, TRecord>.ReadRecordsAsync(
                    reader,
                    format,
                    symbol,
                    date,
                    range,
                    maxSliceDecodesPerRead,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Checks a pack is a day file of the schema, and gets the one symbol-day it holds
        /// </summary>
        /// <exception cref="InvalidDataException">The pack is no day file of the schema, or holds other than one symbol-day of the day its metadata names</exception>
        private static (string Symbol, DateTime Date) ReadSymbolDay<TSource, TRecord>(string path, DbnPackIndex index, DayFileFormat<TSource, TRecord> format)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            string fileName = Path.GetFileName(path);
            string schema;
            DateTime date;
            try
            {
                using(JsonDocument metadata = JsonDocument.Parse(index.Metadata))
                {
                    JsonElement root = metadata.RootElement;
                    if(root.GetProperty("kind").GetString() != "day_file")
                    {
                        throw new InvalidDataException(Invariant($"{fileName} is no day file."));
                    }

                    schema = root.GetProperty("schema").GetString();
                    date = DateTime.ParseExact(root.GetProperty("date").GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture);
                }
            }
            catch(Exception ex) when(ex is JsonException || ex is KeyNotFoundException || ex is InvalidOperationException || ex is FormatException || ex is ArgumentNullException)
            {
                throw new InvalidDataException(Invariant($"{fileName}'s metadata names no day file: {ex.Message}"), ex);
            }

            if(schema != format.Schema)
            {
                throw new InvalidDataException(Invariant($"{fileName} is a day file of {schema}, not {format.Schema}."));
            }

            using(IEnumerator<DbnPackSymbolEntry> entries = index.ListByOffset().GetEnumerator())
            {
                if(index.FormatVersion != 2 || index.SymbolDayCount != 1 || !entries.MoveNext() || entries.Current.Entry.Day != date.Day)
                {
                    throw new InvalidDataException(Invariant($"{fileName} holds {index.SymbolDayCount} symbol-days of DbnPack version {index.FormatVersion}, not {date:yyyy-MM-dd} alone."));
                }

                return (entries.Current.Symbol, date);
            }
        }

        /// <summary>
        /// Writes a day's slices into the scratch stream as their records come, then the whole file into the destination: the magic, the header block, the slices copied from the scratch
        /// stream, the index and the trailer
        /// </summary>
        /// <param name="destination">Where the file goes, or <c>null</c> to measure it only</param>
        /// <param name="scratchStream">Where the slice blocks go until the records end, read back from its start for the copy</param>
        /// <param name="format">The schema's day files</param>
        /// <param name="sliceMetadata">Checked metadata of the day with no instrument id, which each slice's records are encoded under; its header is dropped</param>
        /// <param name="dataset">Databento dataset</param>
        /// <param name="symbol">Raw symbol</param>
        /// <param name="day">UTC day</param>
        /// <param name="records">The day's records</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The file's size in bytes</returns>
        /// <exception cref="InvalidDataException">A record holds a value DBN cannot hold</exception>
        private static async Task<long> WriteToAsync<TSource, TRecord>(
            Stream destination,
            Stream scratchStream,
            DayFileFormat<TSource, TRecord> format,
            DbnMetadata sliceMetadata,
            string dataset,
            string symbol,
            DateTime day,
            IAsyncEnumerable<TRecord> records,
            CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            DbnPackSliceLength sliceLength = DbnPackArchive.GetSliceLength(format.Schema);
            DbnWordTransform[] wordTransforms = DbnPackArchive.GetWordTransforms(format.Schema);
            DbnBlockEncodingChoice encodingChoice = DbnPackArchive.GetBlockEncoding(format.Schema);
            DbnPackSlicer slicer = new(day, sliceLength);
            HashSet<uint> instrumentIds = new();
            List<DbnPackBlock> sliceBlocks = new();
            List<TRecord> sliceRecords = new();
            int currentSlice = -1;
            bool holdsEarlierRecords = false;
            await foreach(TRecord record in records.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                int slice = slicer.Place(format.GetFilterTime(record), out bool isOfEarlierSlice);
                if(slice != currentSlice && sliceRecords.Count > 0)
                {
                    await WriteSliceAsync().ConfigureAwait(false);
                }

                currentSlice = slice;
                holdsEarlierRecords |= isOfEarlierSlice;
                instrumentIds.Add(record.InstrumentId);
                sliceRecords.Add(record);
            }

            if(sliceRecords.Count > 0)
            {
                await WriteSliceAsync().ConfigureAwait(false);
            }

            // the header names every instrument id of the day, so it is written once the records end, as compaction writes the header of a day encoded in parts
            DbnMetadata metadata = DayFile.CreateMetadata(format.DbnSchema, dataset, symbol, day, instrumentIds);
            byte[] headerBytes = await DayFile.EncodeDbnAsync(format, metadata, symbol, day, Array.Empty<TRecord>(), cancellationToken).ConfigureAwait(false);
            byte[] headerBlock = DbnBlock.FromBytesAsTheyAre(headerBytes);
            List<DbnPackBlock> blocks = new(sliceBlocks.Count + 1) { new DbnPackBlock(DbnPackFile.HeaderSlice, false, headerBlock.Length, 0) };
            blocks.AddRange(sliceBlocks);
            DbnPackIndexDay indexDay = new(symbol, (byte)day.Day, DbnPackFile.MagicLength, blocks.ToArray());
            DbnPackIndex index = new(2, ToMetadataJson(dataset, format.Schema, symbol, day), Order, sliceLength, new[] { indexDay });
            long indexOffset = DbnPackFile.MagicLength + headerBlock.Length + scratchStream.Length;
            if(destination == null)
            {
                return indexOffset + index.Encode().Length + DbnPackFile.TrailerLength;
            }

            await destination.WriteAsync(DbnPackFile.Magic02, cancellationToken).ConfigureAwait(false);
            await destination.WriteAsync(headerBlock, cancellationToken).ConfigureAwait(false);
            scratchStream.Position = 0;
            await scratchStream.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
            await DbnPackFile.WriteIndexAndTrailerAsync(destination, index, indexOffset, DbnPackFile.Magic02, cancellationToken).ConfigureAwait(false);
            return destination.Length;

            // encodes the slice's records as DBN, then as the block compaction cuts from the day's DBN for them, writes it, and starts the next slice
            async Task WriteSliceAsync()
            {
                byte[] block;
                using(MemoryStream dbnStream = new())
                {
                    await DayFile.WriteDbnAsync(dbnStream, format, sliceMetadata, symbol, day, sliceRecords, cancellationToken).ConfigureAwait(false);
                    block = EncodeRecords(dbnStream, wordTransforms, encodingChoice);
                }

                await scratchStream.WriteAsync(block, cancellationToken).ConfigureAwait(false);
                sliceBlocks.Add(new DbnPackBlock((byte)currentSlice, holdsEarlierRecords, block.Length, sliceRecords.Count));
                sliceRecords.Clear();
                holdsEarlierRecords = false;
            }
        }

        /// <summary>
        /// Encodes the records of DBN in memory, its header dropped, as a slice's block
        /// </summary>
        private static byte[] EncodeRecords(MemoryStream dbnStream, DbnWordTransform[] wordTransforms, DbnBlockEncodingChoice encodingChoice)
        {
            ReadOnlySpan<byte> dbnBytes = dbnStream.GetBuffer().AsSpan(0, (int)dbnStream.Length);
            return DbnBlock.FromRecords(dbnBytes[DbnBlock.FindRecordsOffset(dbnBytes)..], wordTransforms, DbnBlock.CompressionLevel, encodingChoice);
        }
    }
}
