using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;

using ZstdSharp;

namespace Databento.CSharpApiClient.Caching.Cache
{
    /// <summary>
    /// Reads and writes day files: one symbol's records of one UTC day as zstd-compressed DBN, which Databento's own tools read too, its metadata naming the dataset, schema, day and symbol.
    /// A file of no records is a day cached as empty and final. A day file is written as one zstd frame that states its size, so a read decompresses it into a buffer of that size;
    /// a frame that states none, as 1.9.0 and earlier wrote them, is read as a stream.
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
        /// The largest size a frame may state and still be decompressed into a buffer of that size; a larger one is read as a stream, so a corrupt size cannot ask for an outsized buffer
        /// </summary>
        private const int MaxStatedDayDataSize = 1 << 30;

        /// <summary>
        /// The largest file, or decompressed day, a read rents its buffer for from the shared pool; a larger one gets an array of its own, so no outsized array is kept in the pool
        /// </summary>
        private const int MaxPooledBufferSize = 16 << 20;

        /// <summary>
        /// The most records a day's DBN is encoded from into one buffer in memory, which holds at most 2 GB. A day of more, such as a front-month future's mbp-10 day, is streamed through zstd
        /// into its file, and compacted several whole slices at a time; this many of the largest record, mbp-10's 368 bytes, take 736 MB.
        /// </summary>
        internal const int MaxRecordsEncodedAtOnce = 1 << 21;

        /// <summary>
        /// Compressors and decompressors, taken by a write or read and given back after it, since one serves one call at a time; each pool keeps at most one a processor,
        /// however many calls ran at once
        /// </summary>
        private static readonly ZstdContextPool<Compressor> Compressors = new(() => new Compressor(ZstdLevel), Environment.ProcessorCount);

        private static readonly ZstdContextPool<Decompressor> Decompressors = new(() => new Decompressor(), Environment.ProcessorCount);

        /// <summary>
        /// Reads a day file's records: a <see cref="DbnDayFile"/> when the path ends as one, else zstd-compressed DBN
        /// </summary>
        /// <param name="path">File path</param>
        /// <param name="format">The schema's day files</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <param name="clock">The clock the waits go by while another handle holds the file (<see cref="HeldFileRetry"/>), the open and read tried again from the start;
        /// <c>null</c> for the system's</param>
        /// <param name="range">The time range wanted, or <c>null</c> for the whole day: a <see cref="DbnDayFile"/> then returns the records of the slices the range covers,
        /// every record of the range among them; a <c>.dbn.zst</c> returns its whole day</param>
        /// <param name="maxSliceDecodesPerRead">How many of a <see cref="DbnDayFile"/>'s slices are decoded at once, or <c>null</c> for
        /// <see cref="CachedDatabentoClientOptions.DefaultMaxSliceDecodesPerRead"/></param>
        /// <returns>The records, in the order they were written</returns>
        /// <exception cref="InvalidDataException">The file is not a day file of the schema</exception>
        /// <exception cref="IOException">The file cannot be read, or another handle still holds it after the last try</exception>
        public static Task<TRecord[]> ReadAsync<TSource, TRecord>(
            string path,
            DayFileFormat<TSource, TRecord> format,
            CancellationToken cancellationToken,
            TimeProvider clock = null,
            ArchiveTimeRange? range = null,
            int? maxSliceDecodesPerRead = null)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            if(DbnDayFile.IsDbnDayFilePath(path))
            {
                return DbnDayFile.ReadAsync(path, format, range, cancellationToken, clock, maxSliceDecodesPerRead);
            }

            return HeldFileRetry.RunAsync(() => ReadOnceAsync(path, format, cancellationToken), clock, cancellationToken);
        }

        /// <summary>
        /// Opens and reads a day file once, as <see cref="ReadAsync{TSource, TRecord}"/> says
        /// </summary>
        private static async Task<TRecord[]> ReadOnceAsync<TSource, TRecord>(string path, DayFileFormat<TSource, TRecord> format, CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            FileStream dayFileStream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, useAsync: true);
            await using(dayFileStream.ConfigureAwait(false))
            {
                int compressedLength = checked((int)dayFileStream.Length);
                bool compressedBufferRented = compressedLength <= MaxPooledBufferSize;
                byte[] compressedBuffer = compressedBufferRented ? ArrayPool<byte>.Shared.Rent(compressedLength) : GC.AllocateUninitializedArray<byte>(compressedLength);
                try
                {
                    await dayFileStream.ReadExactlyAsync(compressedBuffer.AsMemory(0, compressedLength), cancellationToken).ConfigureAwait(false);
                    return await ReadZstdDbnAsync(compressedBuffer, compressedLength, format, cancellationToken).ConfigureAwait(false);
                }
                catch(Exception ex) when(ex is ZstdException || ex is EndOfStreamException)
                {
                    throw new InvalidDataException(Invariant($"{Path.GetFileName(path)} is no zstd-compressed DBN: {ex.Message}"), ex);
                }
                finally
                {
                    if(compressedBufferRented)
                    {
                        ArrayPool<byte>.Shared.Return(compressedBuffer);
                    }
                }
            }
        }

        /// <summary>
        /// Writes a day file under a temporary name, then renames it into place, so a reader never sees half a file: a <see cref="DbnDayFile"/> when the path ends as one,
        /// else zstd-compressed DBN
        /// </summary>
        /// <param name="path">File path; its folder is created when missing</param>
        /// <param name="format">The schema's day files</param>
        /// <param name="dataset">Databento dataset, which the metadata names</param>
        /// <param name="symbol">Databento raw symbol of the records</param>
        /// <param name="day">UTC day of the records</param>
        /// <param name="records">The day's records, in Databento's order; empty for a day cached as empty</param>
        /// <param name="overwrite">Whether a file already there is replaced; when not, the file there is kept and this write dropped</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <param name="onDirectoryCreated">Told the folder just created, before the file is; for tests</param>
        /// <param name="maxRecordsEncodedAtOnce">The most records encoded in memory before the file is written; a day of more is streamed into it. For tests</param>
        /// <returns><c>true</c> when the file now holds these records, <c>false</c> when a file already there was kept</returns>
        /// <exception cref="InvalidDataException">A record holds a value DBN cannot hold, as <see cref="DbnWriter"/> refuses it; no file is written</exception>
        /// <exception cref="ArgumentException">The dataset or symbol cannot be written in DBN metadata</exception>
        /// <exception cref="DirectoryNotFoundException">The folder was gone again on the retry: no compaction's doing</exception>
        public static async Task<bool> WriteAsync<TSource, TRecord>(
            string path,
            DayFileFormat<TSource, TRecord> format,
            string dataset,
            string symbol,
            DateTime day,
            IReadOnlyList<TRecord> records,
            bool overwrite,
            CancellationToken cancellationToken,
            Action<string> onDirectoryCreated = null,
            int maxRecordsEncodedAtOnce = MaxRecordsEncodedAtOnce)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            if(DbnDayFile.IsDbnDayFilePath(path))
            {
                ArgumentNullException.ThrowIfNull(records);
                return await DbnDayFile.WriteAsync(path, format, dataset, symbol, day, ToAsyncEnumerable(records), overwrite, cancellationToken, onDirectoryCreated).ConfigureAwait(false);
            }

            DbnMetadata metadata = CreateCheckedMetadata(format, dataset, symbol, day, records);

            // a day streamed into its file is measured first, so a first record DBN cannot hold creates no folder, as a day encoded in memory
            bool streamed = records.Count > maxRecordsEncodedAtOnce;
            long dbnLength = streamed ? await GetDbnLengthAsync(format, metadata, symbol, day, records, cancellationToken).ConfigureAwait(false) : 0;
            ArraySegment<byte> frameBytes = streamed ? default : await EncodeZstdFrameAsync(format, metadata, symbol, day, records, cancellationToken).ConfigureAwait(false);
            return await WriteFileAsync(
                path,
                overwrite,
                async (temporaryFileStream, _) =>
                {
                    if(streamed)
                    {
                        await StreamZstdFrameAsync(temporaryFileStream, format, metadata, symbol, day, records, dbnLength, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await temporaryFileStream.WriteAsync(frameBytes, cancellationToken).ConfigureAwait(false);
                    }
                },
                onDirectoryCreated).ConfigureAwait(false);
        }

        /// <summary>
        /// Writes a file under a temporary name in its folder, flushed to disk, then renames it into place, so a reader never sees half a file; the temporary file is gone either way
        /// </summary>
        /// <param name="path">File path; its folder is created when missing</param>
        /// <param name="overwrite">Whether a file already there is replaced; when not, the file there is kept and this write dropped</param>
        /// <param name="writeContentAsync">Writes the file's content into the temporary file, told its path, beside which it may keep files of its own that end in <c>.tmp</c></param>
        /// <param name="onDirectoryCreated">Told the folder just created, before the file is; for tests</param>
        /// <returns><c>true</c> when the file is now in place, <c>false</c> when a file already there was kept</returns>
        /// <exception cref="DirectoryNotFoundException">The folder was gone again on the retry: no compaction's doing</exception>
        internal static async Task<bool> WriteFileAsync(string path, bool overwrite, Func<FileStream, string, Task> writeContentAsync, Action<string> onDirectoryCreated)
        {
            string temporaryPath = Invariant($"{path}.{Guid.NewGuid():N}.tmp");
            try
            {
                FileStream temporaryFileStream = CreateTemporaryFile(temporaryPath, onDirectoryCreated);
                await using(temporaryFileStream.ConfigureAwait(false))
                {
                    await writeContentAsync(temporaryFileStream, temporaryPath).ConfigureAwait(false);
                    temporaryFileStream.Flush(flushToDisk: true);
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
        /// Gets the size a day file of these records takes, written as <see cref="WriteAsync"/> writes the schema's day files, a <see cref="DbnDayFile"/> for the order-book schemas,
        /// without writing it
        /// </summary>
        /// <returns>The file's size in bytes</returns>
        /// <exception cref="InvalidDataException">A record holds a value DBN cannot hold</exception>
        public static async Task<long> MeasureAsync<TSource, TRecord>(
            DayFileFormat<TSource, TRecord> format,
            string dataset,
            string symbol,
            DateTime day,
            IReadOnlyList<TRecord> records,
            CancellationToken cancellationToken,
            int maxRecordsEncodedAtOnce = MaxRecordsEncodedAtOnce)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            if(DbnDayFile.IsUsedFor(format.Schema))
            {
                ArgumentNullException.ThrowIfNull(records);
                return await DbnDayFile.MeasureAsync(format, dataset, symbol, day, ToAsyncEnumerable(records), cancellationToken).ConfigureAwait(false);
            }

            DbnMetadata metadata = CreateCheckedMetadata(format, dataset, symbol, day, records);
            if(records.Count <= maxRecordsEncodedAtOnce)
            {
                return (await EncodeZstdFrameAsync(format, metadata, symbol, day, records, cancellationToken).ConfigureAwait(false)).Count;
            }

            long dbnLength = await GetDbnLengthAsync(format, metadata, symbol, day, records, cancellationToken).ConfigureAwait(false);
            using(LengthCountingStream countingStream = new())
            {
                await StreamZstdFrameAsync(countingStream, format, metadata, symbol, day, records, dbnLength, cancellationToken).ConfigureAwait(false);
                return countingStream.Length;
            }
        }

        /// <summary>
        /// Encodes a day's records as the DBN a day file of them holds, uncompressed
        /// </summary>
        /// <returns>The DBN bytes, header and records</returns>
        /// <exception cref="InvalidDataException">A record holds a value DBN cannot hold</exception>
        /// <exception cref="ArgumentException">The dataset or symbol cannot be written in DBN metadata</exception>
        public static async Task<byte[]> EncodeDbnAsync<TSource, TRecord>(
            DayFileFormat<TSource, TRecord> format,
            string dataset,
            string symbol,
            DateTime day,
            IReadOnlyList<TRecord> records,
            CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            DbnMetadata metadata = CreateCheckedMetadata(format, dataset, symbol, day, records);
            using(MemoryStream dbnStream = await EncodeDbnStreamAsync(format, metadata, symbol, day, records, cancellationToken).ConfigureAwait(false))
            {
                return dbnStream.ToArray();
            }
        }

        /// <summary>
        /// Encodes records as DBN under a day's metadata, uncompressed: some of a day's records, its metadata that of the whole day
        /// </summary>
        /// <exception cref="InvalidDataException">A record holds a value DBN cannot hold</exception>
        internal static async Task<byte[]> EncodeDbnAsync<TSource, TRecord>(
            DayFileFormat<TSource, TRecord> format,
            DbnMetadata metadata,
            string symbol,
            DateTime day,
            IReadOnlyList<TRecord> records,
            CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            using(MemoryStream dbnStream = await EncodeDbnStreamAsync(format, metadata, symbol, day, records, cancellationToken).ConfigureAwait(false))
            {
                return dbnStream.ToArray();
            }
        }

        /// <summary>
        /// Gets the metadata of a day file: its dataset, schema and day, its symbol, and that symbol's mapping from each instrument id of its records over the day,
        /// which a reader maps the records' symbol from
        /// </summary>
        internal static DbnMetadata CreateMetadata<TRecord>(DbnSchema schema, string dataset, string symbol, DateTime day, IReadOnlyList<TRecord> records)
            where TRecord : IRecord
        {
            return CreateMetadata(schema, dataset, symbol, day, records.Select(record => record.InstrumentId));
        }

        /// <summary>
        /// Gets the metadata of a day file of records of the instrument ids given, as <see cref="CreateMetadata{TRecord}"/> does
        /// </summary>
        internal static DbnMetadata CreateMetadata(DbnSchema schema, string dataset, string symbol, DateTime day, IEnumerable<uint> instrumentIds)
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
                        Intervals = instrumentIds.Distinct().Order().Select(instrumentId => new DbnMappingInterval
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
        /// Creates the folder, then the temporary file in it. A compaction deletes a day folder it emptied, so the folder may be gone between the two: it is created once more.
        /// Once the temporary file is in it, the folder is never empty, so no compaction deletes it.
        /// </summary>
        private static FileStream CreateTemporaryFile(string temporaryPath, Action<string> onDirectoryCreated)
        {
            string directory = Path.GetDirectoryName(temporaryPath);
            for(int attempt = 1; ; ++attempt)
            {
                Directory.CreateDirectory(directory);
                onDirectoryCreated?.Invoke(directory);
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
        internal static DbnMetadata CreateCheckedMetadata<TSource, TRecord>(DayFileFormat<TSource, TRecord> format, string dataset, string symbol, DateTime day, IReadOnlyList<TRecord> records)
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
        /// Encodes the records, under checked metadata, as uncompressed DBN into a stream in memory, for the caller to dispose
        /// </summary>
        /// <exception cref="InvalidDataException">A record holds a value DBN cannot hold</exception>
        private static async Task<MemoryStream> EncodeDbnStreamAsync<TSource, TRecord>(
            DayFileFormat<TSource, TRecord> format,
            DbnMetadata metadata,
            string symbol,
            DateTime day,
            IReadOnlyList<TRecord> records,
            CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            MemoryStream dbnStream = new();
            try
            {
                await WriteDbnAsync(dbnStream, format, metadata, symbol, day, records, cancellationToken).ConfigureAwait(false);
                return dbnStream;
            }
            catch
            {
                await dbnStream.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>
        /// Writes the records, under checked metadata, as uncompressed DBN into a stream
        /// </summary>
        /// <exception cref="InvalidDataException">A record holds a value DBN cannot hold</exception>
        internal static async Task WriteDbnAsync<TSource, TRecord>(
            Stream destination,
            DayFileFormat<TSource, TRecord> format,
            DbnMetadata metadata,
            string symbol,
            DateTime day,
            IReadOnlyList<TRecord> records,
            CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            try
            {
                await format.WriteDbn(destination, metadata, ToAsyncEnumerable(records), cancellationToken).ConfigureAwait(false);
            }
            catch(ArgumentException ex)
            {
                throw new InvalidDataException(Invariant($"A record of {symbol} {day:yyyy-MM-dd} cannot be written as DBN: {ex.Message}"), ex);
            }
        }

        /// <summary>
        /// Gets the size of the records' DBN without encoding it all: the header's size and the first record's times the records, as a day file's records are all of one schema and size
        /// </summary>
        /// <exception cref="InvalidDataException">The first record holds a value DBN cannot hold</exception>
        private static async Task<long> GetDbnLengthAsync<TSource, TRecord>(
            DayFileFormat<TSource, TRecord> format,
            DbnMetadata metadata,
            string symbol,
            DateTime day,
            IReadOnlyList<TRecord> records,
            CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            long headerLength = (await EncodeDbnAsync(format, metadata, symbol, day, Array.Empty<TRecord>(), cancellationToken).ConfigureAwait(false)).Length;
            long recordLength = (await EncodeDbnAsync(format, metadata, symbol, day, new[] { records[0] }, cancellationToken).ConfigureAwait(false)).Length - headerLength;
            return headerLength + (recordLength * records.Count);
        }

        /// <summary>
        /// Streams the records, under checked metadata, as DBN through zstd into a stream, as one frame that states its size, as <see cref="EncodeZstdFrameAsync"/> makes it, without holding
        /// the DBN in memory; zstd refuses a frame of another size than <paramref name="dbnLength"/>. A write that fails leaves the frame unfinished, so its error is the one told.
        /// </summary>
        /// <exception cref="InvalidDataException">A record holds a value DBN cannot hold</exception>
        private static async Task StreamZstdFrameAsync<TSource, TRecord>(
            Stream destination,
            DayFileFormat<TSource, TRecord> format,
            DbnMetadata metadata,
            string symbol,
            DateTime day,
            IReadOnlyList<TRecord> records,
            long dbnLength,
            CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            CompressionStream zstdStream = new(destination, ZstdLevel, leaveOpen: true);
            try
            {
                zstdStream.SetPledgedSrcSize((ulong)dbnLength);
                await WriteDbnAsync(zstdStream, format, metadata, symbol, day, records, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // ending the frame would fail on its pledged size and hide the error in flight; the caller drops what was written
                try
                {
                    zstdStream.Dispose();
                }
                catch(Exception ex) when(ex is ZstdException || ex is IOException)
                {
                }

                throw;
            }

            await zstdStream.DisposeAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// Encodes the records, under checked metadata, as DBN compressed into one zstd frame, which states its size
        /// </summary>
        /// <returns>The frame</returns>
        /// <exception cref="InvalidDataException">A record holds a value DBN cannot hold</exception>
        private static async Task<ArraySegment<byte>> EncodeZstdFrameAsync<TSource, TRecord>(
            DayFileFormat<TSource, TRecord> format,
            DbnMetadata metadata,
            string symbol,
            DateTime day,
            IReadOnlyList<TRecord> records,
            CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            using(MemoryStream dbnStream = await EncodeDbnStreamAsync(format, metadata, symbol, day, records, cancellationToken).ConfigureAwait(false))
            {
                // compressed from the stream's own buffer, not a copy of it
                return CompressToZstdFrame(dbnStream.GetBuffer().AsSpan(0, (int)dbnStream.Length));
            }
        }

        /// <summary>
        /// Compresses DBN as one zstd frame, which states its size
        /// </summary>
        /// <param name="dbnBytes">The DBN, uncompressed</param>
        /// <returns>The frame's bytes</returns>
        private static ArraySegment<byte> CompressToZstdFrame(ReadOnlySpan<byte> dbnBytes)
        {
            byte[] frameBuffer = GC.AllocateUninitializedArray<byte>(Compressor.GetCompressBound(dbnBytes.Length));
            Compressor compressor = Compressors.Rent();
            try
            {
                int frameLength = compressor.Wrap(dbnBytes, frameBuffer);
                return new ArraySegment<byte>(frameBuffer, 0, frameLength);
            }
            finally
            {
                Compressors.Return(compressor);
            }
        }

        /// <summary>
        /// Reads a day file's records from its compressed bytes: decompressed into a buffer of the size its frame states, or as a stream when it states none,
        /// or more than <see cref="MaxStatedDayDataSize"/>, or zstd fails it there (another frame after the first, or corrupt bytes)
        /// </summary>
        /// <param name="compressedBuffer">The file's bytes, its first <paramref name="compressedLength"/></param>
        /// <param name="compressedLength">The file's length</param>
        /// <param name="format">The schema's day files</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <exception cref="ZstdException">The bytes are no zstd</exception>
        /// <exception cref="EndOfStreamException">The bytes end within a frame</exception>
        /// <exception cref="InvalidDataException">The DBN is not of the schema</exception>
        private static async Task<TRecord[]> ReadZstdDbnAsync<TSource, TRecord>(
            byte[] compressedBuffer,
            int compressedLength,
            DayFileFormat<TSource, TRecord> format,
            CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            ulong? statedDayDataSize = ZstdFrame.GetStatedContentSize(compressedBuffer.AsSpan(0, compressedLength));
            if(statedDayDataSize <= MaxStatedDayDataSize
                && TryDecompressToStatedSize(compressedBuffer.AsSpan(0, compressedLength), (int)statedDayDataSize.Value, out byte[] dbnBuffer, out int dbnLength, out bool dbnBufferRented))
            {
                try
                {
                    using(MemoryStream dbnStream = new(dbnBuffer, 0, dbnLength, writable: false))
                    {
                        return await ToArrayAsync(format.ReadDbn(dbnStream, cancellationToken), cancellationToken).ConfigureAwait(false);
                    }
                }
                finally
                {
                    if(dbnBufferRented)
                    {
                        ArrayPool<byte>.Shared.Return(dbnBuffer);
                    }
                }
            }

            using(MemoryStream compressedStream = new(compressedBuffer, 0, compressedLength, writable: false))
            {
                DecompressionStream dbnStream = new(compressedStream, leaveOpen: true);
                await using(dbnStream.ConfigureAwait(false))
                {
                    return await ToArrayAsync(format.ReadDbn(dbnStream, cancellationToken), cancellationToken).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Decompresses a frame into a buffer of the size it states: rented from the shared pool up to <see cref="MaxPooledBufferSize"/>,
        /// so such a read takes no fresh memory, else an array of its own
        /// </summary>
        /// <param name="frameBytes">The frame's bytes</param>
        /// <param name="statedDayDataSize">The size its header states</param>
        /// <param name="dbnBuffer">The buffer, its first <paramref name="dbnLength"/> bytes the decompressed DBN</param>
        /// <param name="dbnLength">How many bytes zstd decompressed</param>
        /// <param name="dbnBufferRented">Whether <paramref name="dbnBuffer"/> was rented, for the caller to return</param>
        /// <returns><c>false</c> when zstd fails it, for the stream to read it or tell what is wrong</returns>
        internal static bool TryDecompressToStatedSize(ReadOnlySpan<byte> frameBytes, int statedDayDataSize, out byte[] dbnBuffer, out int dbnLength, out bool dbnBufferRented)
        {
            dbnBufferRented = statedDayDataSize > 0 && statedDayDataSize <= MaxPooledBufferSize;
            dbnBuffer = dbnBufferRented ? ArrayPool<byte>.Shared.Rent(statedDayDataSize) : GC.AllocateUninitializedArray<byte>(statedDayDataSize);
            Decompressor decompressor = Decompressors.Rent();
            try
            {
                dbnLength = decompressor.Unwrap(frameBytes, dbnBuffer.AsSpan(0, statedDayDataSize));
                return true;
            }
            catch(ZstdException)
            {
                if(dbnBufferRented)
                {
                    ArrayPool<byte>.Shared.Return(dbnBuffer);
                }

                dbnBuffer = null;
                dbnLength = 0;
                dbnBufferRented = false;
                return false;
            }
            finally
            {
                Decompressors.Return(decompressor);
            }
        }

        private static uint ToDate(DateTime day)
        {
            return (uint)(day.Year * 10000 + day.Month * 100 + day.Day);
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

        internal static async IAsyncEnumerable<TRecord> ToAsyncEnumerable<TRecord>(IReadOnlyList<TRecord> records, [EnumeratorCancellation] CancellationToken cancellationToken = default)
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
