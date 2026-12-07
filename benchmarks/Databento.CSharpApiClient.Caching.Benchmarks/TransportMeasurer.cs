using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

using Databento.CSharpApiClient.Caching.Archive.DbnPack;
using Databento.CSharpApiClient.Caching.Cache;

using ZstdSharp;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// Sends responses both ways and adds up what each took, on the calling thread: as a stream, the response's records merged by time and compressed whole with zstd at each level, and as blocks,
    /// each symbol-day's slices encoded as compaction encodes them, at zstd level 3, under each <see cref="DbnBlockEncodingChoice"/>. Every response is decoded back and checked to hold exactly
    /// its records.
    /// Only records are sent: a response's metadata, once for a stream and once a symbol-day for blocks, is left out of both. Each level keeps one compressor, and the decodes one decompressor,
    /// as blocks keep pooled ones, so no encode or decode pays for setting one up. It also counts the models that send what is stored: the blocks compaction wrote and the day files, as they are,
    /// and, for a window smaller than a stored unit, each decoded on the server, cut to the window and encoded again.
    /// </summary>
    internal sealed class TransportMeasurer : IDisposable
    {
        /// <summary>
        /// Where a DBN record keeps <c>ts_event</c>: after its length, record type, publisher and instrument, in every schema
        /// </summary>
        private const int EventTimeOffset = 8;

        /// <summary>
        /// The name of the blocks compaction wrote, sent as they are
        /// </summary>
        public const string Stored = "DbnBlock stored";

        /// <summary>
        /// The name of the day files, each a symbol-day's DBN compressed whole with zstd at level 3, header and all, sent as they are
        /// </summary>
        public const string StoredDayFiles = "zstd day files stored";

        /// <summary>
        /// The name of the day files decoded on the server, cut to the window asked for and compressed again with zstd at level 3
        /// </summary>
        public const string FilteredDayFiles = "zstd day files filtered";

        /// <summary>
        /// The name of the stored blocks decoded on the server, cut to the window asked for and encoded again as a block a symbol-day, as compaction encodes
        /// </summary>
        public const string FilteredBlocks = "DbnBlock filtered";

        /// <summary>
        /// The models that send what is stored, after the encodings the server makes for each response, in this order
        /// </summary>
        private static readonly string[] StoredModels = { Stored, StoredDayFiles, FilteredDayFiles, FilteredBlocks };

        /// <summary>
        /// Gets whether an encoding sends what is stored, as it is or cut on the server, rather than encoding each response from its records
        /// </summary>
        public static bool IsStoredModel(string encoding)
        {
            return StoredModels.Contains(encoding);
        }

        private static readonly DbnBlockEncodingChoice[] BlockChoices = Enum.GetValues<DbnBlockEncodingChoice>();

        private readonly int[] levels;

        private readonly Compressor[] compressors;

        private readonly Decompressor decompressor = new();

        private readonly Compressor filterCompressor = new(DbnBlock.CompressionLevel);

        private readonly DbnWordTransform[] wordTransforms;

        private readonly DbnBlockEncodingChoice storedEncoding;

        /// <summary>
        /// Each encoding's bytes and times, by encoding: the stream at each of <see cref="levels"/>, then the blocks under each of <see cref="BlockChoices"/>
        /// </summary>
        private readonly long[] bytes;

        private readonly long[] encodeTicks;

        private readonly long[] decodeTicks;

        private readonly long[] blocks;

        private readonly long[] zstdBlocks;

        private readonly long[] excessRecordBytes;

        private readonly long[] keptRecordBytes;

        private readonly long[] pricedRecords;

        private readonly long[] pricedUnpackedBytes;

        private readonly long[] unpricedUnits;

        private readonly int[] pricedResponses;

        private readonly bool[] sent;

        private readonly int[] skipped;

        private int responses;

        private int minSymbolDays;

        private int maxSymbolDays;

        private long records;

        private long recordBytes;

        /// <param name="levels">The zstd levels to compress a stream at, reported in ascending order</param>
        /// <param name="wordTransforms">The schema's transforms, as compaction writes its blocks with</param>
        /// <param name="storedEncoding">The encoding compaction writes the schema's blocks in, which the blocks cut on the server are encoded in again</param>
        public TransportMeasurer(IReadOnlyList<int> levels, DbnWordTransform[] wordTransforms, DbnBlockEncodingChoice storedEncoding = DbnBlockEncodingChoice.WordTransformShuffleZstd)
        {
            this.levels = levels.Order().ToArray();
            this.compressors = this.levels.Select(level => new Compressor(level)).ToArray();
            this.wordTransforms = wordTransforms;
            this.storedEncoding = storedEncoding;
            int encodings = this.levels.Length + BlockChoices.Length + StoredModels.Length;
            this.bytes = new long[encodings];
            this.encodeTicks = new long[encodings];
            this.decodeTicks = new long[encodings];
            this.blocks = new long[encodings];
            this.zstdBlocks = new long[encodings];
            this.excessRecordBytes = new long[encodings];
            this.keptRecordBytes = new long[encodings];
            this.pricedRecords = new long[encodings];
            this.pricedUnpackedBytes = new long[encodings];
            this.unpricedUnits = new long[encodings];
            this.pricedResponses = new int[encodings];
            this.sent = new bool[encodings];
            this.skipped = new int[encodings];
        }

        /// <summary>
        /// Merges symbol-days' records into one stream by <c>ts_event</c>, each symbol-day's records staying in their own order; of records of one time, those of the symbol-day listed first
        /// come first. A response's order only moves its bytes; the stream holds the same records whichever time it is ordered by.
        /// </summary>
        public static byte[] MergeByTime(IReadOnlyList<TransportDay> days)
        {
            byte[] merged = new byte[days.Sum(day => (long)day.Records.Length)];
            int[] at = new int[days.Count];
            PriorityQueue<int, (ulong EventTime, int Day)> next = new();
            for(int day = 0; day < days.Count; ++day)
            {
                if(!days[day].Records.IsEmpty)
                {
                    next.Enqueue(day, (EventTime(days[day].Records.Span, 0), day));
                }
            }

            int written = 0;
            while(next.TryDequeue(out int day, out _))
            {
                ReadOnlySpan<byte> dayRecords = days[day].Records.Span;
                int recordLength = dayRecords[at[day]] * 4;
                dayRecords.Slice(at[day], recordLength).CopyTo(merged.AsSpan(written));
                written += recordLength;
                at[day] += recordLength;
                if(at[day] < dayRecords.Length)
                {
                    next.Enqueue(day, (EventTime(dayRecords, at[day]), day));
                }
            }

            return merged;
        }

        /// <summary>
        /// Sends a response both ways without counting it, so each level's code and buffers are ready before the first response timed
        /// </summary>
        /// <exception cref="InvalidDataException">A decode gave back other bytes than were encoded</exception>
        public void WarmUp(IReadOnlyList<TransportDay> response)
        {
            this.Send(response, count: false);
        }

        /// <summary>
        /// Sends a response both ways, timing each encode and decode, and checks each decode gives back its records
        /// </summary>
        /// <param name="response">The response's symbol-days</param>
        /// <exception cref="InvalidDataException">A decode gave back other bytes than were encoded</exception>
        public void Add(IReadOnlyList<TransportDay> response)
        {
            int recordsBytes = this.Send(response, count: true);
            this.minSymbolDays = this.responses == 0 ? response.Count : Math.Min(this.minSymbolDays, response.Count);
            this.maxSymbolDays = Math.Max(this.maxSymbolDays, response.Count);
            this.responses++;
            this.records += response.Sum(day => (long)day.RecordCount);
            this.recordBytes += recordsBytes;
        }

        /// <summary>
        /// Gets what the responses added so far took
        /// </summary>
        public TransportResult Result(string dataset, string schema, string shape)
        {
            TransportResult result = new()
            {
                Dataset = dataset,
                Schema = schema,
                Shape = shape,
                Responses = this.responses,
                MinSymbolDays = this.minSymbolDays,
                MaxSymbolDays = this.maxSymbolDays,
                Records = this.records,
                RecordBytes = this.recordBytes,
            };
            int stored = this.levels.Length + BlockChoices.Length;
            for(int index = 0; index < this.bytes.Length; ++index)
            {
                if(index >= stored && !this.sent[index] && this.skipped[index] == 0)
                {
                    continue;
                }

                result.Encodings.Add(new TransportEncodingResult
                {
                    Encoding = index < this.levels.Length ? Invariant($"zstd {this.levels[index]}")
                        : index < stored ? Invariant($"DbnBlock {BlockChoices[index - this.levels.Length]}")
                        : StoredModels[index - stored],
                    Bytes = this.bytes[index],
                    EncodeMs = this.encodeTicks[index] * 1000.0 / Stopwatch.Frequency,
                    DecodeMs = this.decodeTicks[index] * 1000.0 / Stopwatch.Frequency,
                    Blocks = this.blocks[index],
                    ZstdBlocks = this.zstdBlocks[index],
                    ExcessRecordBytes = this.excessRecordBytes[index],
                    KeptRecordBytes = this.keptRecordBytes[index],
                    PricedRecords = this.pricedRecords[index],
                    PricedUnpackedBytes = this.pricedUnpackedBytes[index],
                    UnpricedUnits = this.unpricedUnits[index],
                    PricedResponses = this.pricedResponses[index],
                    SkippedResponses = this.skipped[index],
                });
            }

            return result;
        }

        /// <summary>
        /// Counts a response sent as the blocks compaction stored, as they are: the server's time to read them, which the caller timed, and the client's to decode them and find
        /// the records in the window asked for, each symbol-day's then checked to be exactly its records, outside the time. Called after <see cref="Add"/> for the same response,
        /// which counts the response itself.
        /// </summary>
        /// <param name="response">The response's symbol-days</param>
        /// <param name="reads">The blocks read for each symbol-day, in the same order</param>
        /// <param name="readTicks">The <see cref="Stopwatch"/> ticks the reads took</param>
        /// <param name="count">Whether to count the response, <c>false</c> for a warm-up</param>
        /// <exception cref="InvalidDataException">A day's kept records are not exactly its records</exception>
        public void AddStored(IReadOnlyList<TransportDay> response, IReadOnlyList<StoredRead> reads, long readTicks, bool count = true)
        {
            byte[][][] decoded = new byte[response.Count][][];
            bool[][][] inWindow = new bool[response.Count][][];
            long start = Stopwatch.GetTimestamp();
            for(int day = 0; day < response.Count; ++day)
            {
                decoded[day] = new byte[reads[day].SliceBlocks.Count][];
                for(int block = 0; block < decoded[day].Length; ++block)
                {
                    decoded[day][block] = DbnBlock.Decode(reads[day].SliceBlocks[block].Span);
                }

                inWindow[day] = FindWindow(response[day], reads[day].FirstRecords, decoded[day].Select(records => records.Length).ToArray());
            }

            long end = Stopwatch.GetTimestamp();
            long decodedBytes = 0;
            long keptBytes = 0;
            for(int day = 0; day < response.Count; ++day)
            {
                byte[] kept = Keep(response[day].RecordSize, AsMemory(decoded[day]), inWindow[day]);
                if(!kept.AsSpan().SequenceEqual(response[day].Records.Span))
                {
                    throw new InvalidDataException(Invariant($"{response[day].SymbolDay?.Symbol}'s stored blocks did not give back its {response[day].Records.Length:N0} bytes of records."));
                }

                decodedBytes += decoded[day].Sum(records => (long)records.Length);
                keptBytes += kept.Length;
            }

            // what a server could price the response at from the files' index alone, without decoding: the records of the blocks it sends, and their size unpacked
            long pricedRecords = reads.Sum(read => read.RecordCounts.Sum(recordCount => (long)recordCount));
            long pricedBytes = response.Zip(reads, (day, read) => (long)day.RecordSize * read.RecordCounts.Sum()).Sum();
            if(pricedBytes != decodedBytes)
            {
                throw new InvalidDataException(Invariant($"The index priced the stored blocks at {pricedBytes:N0} bytes of records; they decoded to {decodedBytes:N0}."));
            }

            if(count)
            {
                int encoding = this.IndexOf(Stored);
                this.sent[encoding] = true;
                this.Count(encoding, reads.Sum(read => read.SliceBlocks.Sum(block => (long)block.Length)), readTicks, end - start);
                this.blocks[encoding] += reads.Sum(read => read.SliceBlocks.Count);
                this.zstdBlocks[encoding] += reads.Sum(read => read.SliceBlocks.Count(block => block.Span[0] == (byte)DbnBlockEncoding.Zstd));
                this.excessRecordBytes[encoding] += decodedBytes - keptBytes;
                this.keptRecordBytes[encoding] += keptBytes;
                this.pricedRecords[encoding] += pricedRecords;
                this.pricedUnpackedBytes[encoding] += pricedBytes;
                this.pricedResponses[encoding]++;
            }
        }

        /// <summary>
        /// Counts a response sent as the day files hold it, each file as it is: the server's time to read them, which the caller timed, and the client's to decompress them and find
        /// the records in the window asked for, each symbol-day's then checked to be exactly its records. Its price is the DBN size each file's zstd frame states, read without decoding;
        /// a file 1.9 or earlier wrote states none, and is counted as one the server could not price so.
        /// Called after <see cref="Add"/> for the same response.
        /// </summary>
        /// <param name="response">The response's symbol-days</param>
        /// <param name="files">Each symbol-day's day file, its bytes as they are on disk, in the same order</param>
        /// <param name="readTicks">The <see cref="Stopwatch"/> ticks the reads took</param>
        /// <param name="count">Whether to count the response, <c>false</c> for a warm-up</param>
        /// <exception cref="InvalidDataException">A day's kept records are not exactly its records, or a file states another size than it decodes to</exception>
        public void AddStoredDayFiles(IReadOnlyList<TransportDay> response, IReadOnlyList<byte[]> files, long readTicks, bool count = true)
        {
            // each day's DBN is decoded into a buffer of its size, made before the timing, as the stream's is
            byte[][] dbn = files.Select(this.NewDecodeBuffer).ToArray();
            int[] recordsOffsets = new int[response.Count];
            bool[][][] inWindow = new bool[response.Count][][];
            long start = Stopwatch.GetTimestamp();
            for(int day = 0; day < response.Count; ++day)
            {
                this.decompressor.Unwrap(files[day], dbn[day]);
                recordsOffsets[day] = DbnBlock.FindRecordsOffset(dbn[day]);
                inWindow[day] = FindWindow(response[day], new[] { 0 }, new[] { dbn[day].Length - recordsOffsets[day] });
            }

            long end = Stopwatch.GetTimestamp();
            long decodedBytes = 0;
            long keptBytes = 0;
            long pricedBytes = 0;
            int unpriced = 0;
            for(int day = 0; day < response.Count; ++day)
            {
                ReadOnlyMemory<byte> records = dbn[day].AsMemory(recordsOffsets[day]);
                byte[] kept = Keep(response[day].RecordSize, new[] { records }, inWindow[day]);
                if(!kept.AsSpan().SequenceEqual(response[day].Records.Span))
                {
                    throw new InvalidDataException(Invariant($"{response[day].SymbolDay?.Symbol}'s day file did not give back its {response[day].Records.Length:N0} bytes of records."));
                }

                ulong? stated = ZstdFrame.GetStatedContentSize(files[day]);
                if(!stated.HasValue)
                {
                    unpriced++;
                }
                else if(stated.Value != (ulong)dbn[day].Length)
                {
                    throw new InvalidDataException(Invariant($"{response[day].SymbolDay?.Symbol}'s day file states {stated} bytes; it decoded to {dbn[day].Length:N0}."));
                }
                else
                {
                    pricedBytes += dbn[day].Length;
                }

                decodedBytes += records.Length;
                keptBytes += kept.Length;
            }

            if(count)
            {
                int encoding = this.IndexOf(StoredDayFiles);
                this.sent[encoding] = true;
                this.Count(encoding, files.Sum(file => (long)file.Length), readTicks, end - start);
                this.excessRecordBytes[encoding] += decodedBytes - keptBytes;
                this.keptRecordBytes[encoding] += keptBytes;
                this.unpricedUnits[encoding] += unpriced;

                // a response is priced only when every file of it states its size, so the mean is over whole responses
                if(unpriced == 0)
                {
                    this.pricedUnpackedBytes[encoding] += pricedBytes;
                    this.pricedResponses[encoding]++;
                }
            }
        }

        /// <summary>
        /// Counts a response of a window smaller than a stored unit sent cut to the window: the server decodes the day files, keeps the window's records and compresses them again with zstd
        /// at level 3, and decodes the stored blocks, keeps the window's records and encodes them again as a block a symbol-day in the encoding compaction writes them in; the client decodes
        /// what it gets, checked to be exactly the records. The server's decode, cut and encode count as its encode. Called after <see cref="Add"/> for the same response, for an hour of
        /// a schema stored a day to a unit.
        /// </summary>
        /// <param name="response">The response's symbol-days, each of an hour</param>
        /// <param name="files">Each symbol-day's day file, as it is on disk, in the same order</param>
        /// <param name="reads">Each symbol-day's stored blocks as read, in the same order; <c>null</c> when the cache holds none, so only the day files are cut</param>
        /// <param name="count">Whether to count the response, <c>false</c> for a warm-up</param>
        /// <exception cref="InvalidDataException">A response cut to its window did not decode to exactly its records</exception>
        public void AddFiltered(IReadOnlyList<TransportDay> response, IReadOnlyList<byte[]> files, IReadOnlyList<StoredRead> reads, bool count = true)
        {
            // day files: decompress, keep the window, compress the window again; the buffers are made before the timing, as the stream's are
            byte[][] dbn = files.Select(this.NewDecodeBuffer).ToArray();
            byte[][] frames = new byte[response.Count][];
            long start = Stopwatch.GetTimestamp();
            for(int day = 0; day < response.Count; ++day)
            {
                this.decompressor.Unwrap(files[day], dbn[day]);
                ReadOnlyMemory<byte> records = dbn[day].AsMemory(DbnBlock.FindRecordsOffset(dbn[day]));
                byte[] kept = Keep(response[day].RecordSize, new[] { records }, FindWindow(response[day], new[] { 0 }, new[] { records.Length }));
                frames[day] = this.filterCompressor.Wrap(kept).ToArray();
            }

            long encoded = Stopwatch.GetTimestamp();
            byte[][] decoded = response.Select(day => new byte[day.Records.Length]).ToArray();
            long decodeStart = Stopwatch.GetTimestamp();
            for(int day = 0; day < response.Count; ++day)
            {
                this.decompressor.Unwrap(frames[day], decoded[day]);
            }

            long end = Stopwatch.GetTimestamp();
            CheckEachDay(response, decoded, FilteredDayFiles);
            if(count)
            {
                int encoding = this.IndexOf(FilteredDayFiles);
                this.sent[encoding] = true;
                this.Count(encoding, frames.Sum(frame => (long)frame.Length), encoded - start, end - decodeStart);
            }

            if(reads == null)
            {
                return;
            }

            // stored blocks: decode, keep the window, encode it again as a block a symbol-day, as compaction encodes the schema
            byte[][] blocksSent = new byte[response.Count][];
            start = Stopwatch.GetTimestamp();
            for(int day = 0; day < response.Count; ++day)
            {
                byte[][] dayBlocks = reads[day].SliceBlocks.Select(block => DbnBlock.Decode(block.Span)).ToArray();
                bool[][] inWindow = FindWindow(response[day], reads[day].FirstRecords, dayBlocks.Select(records => records.Length).ToArray());
                byte[] kept = Keep(response[day].RecordSize, AsMemory(dayBlocks), inWindow);
                blocksSent[day] = kept.Length == 0 ? Array.Empty<byte>() : DbnBlock.FromRecords(kept, this.wordTransforms, DbnBlock.CompressionLevel, this.storedEncoding);
            }

            encoded = Stopwatch.GetTimestamp();
            decoded = blocksSent.Select(block => block.Length == 0 ? Array.Empty<byte>() : DbnBlock.Decode(block)).ToArray();
            end = Stopwatch.GetTimestamp();
            CheckEachDay(response, decoded, FilteredBlocks);
            if(count)
            {
                int encoding = this.IndexOf(FilteredBlocks);
                this.sent[encoding] = true;
                this.Count(encoding, blocksSent.Sum(block => (long)block.Length), encoded - start, end - encoded);
                this.blocks[encoding] += blocksSent.Count(block => block.Length > 0);
            }
        }

        /// <summary>
        /// Counts a response whose stored blocks could not be sent, as a symbol-day of it is in no DbnPack file of the cache; for an hour, its cut blocks neither
        /// </summary>
        public void SkipStored(bool hour = false)
        {
            this.skipped[this.IndexOf(Stored)]++;
            if(hour)
            {
                this.skipped[this.IndexOf(FilteredBlocks)]++;
            }
        }

        public void Dispose()
        {
            foreach(Compressor compressor in this.compressors)
            {
                compressor.Dispose();
            }

            this.filterCompressor.Dispose();
            this.decompressor.Dispose();
        }

        /// <summary>
        /// Checks each symbol-day of a response decoded to exactly its records
        /// </summary>
        /// <exception cref="InvalidDataException">One did not</exception>
        private static void CheckEachDay(IReadOnlyList<TransportDay> response, byte[][] decoded, string model)
        {
            for(int day = 0; day < response.Count; ++day)
            {
                if(!decoded[day].AsSpan().SequenceEqual(response[day].Records.Span))
                {
                    throw new InvalidDataException(Invariant($"{response[day].SymbolDay?.Symbol} sent as {model} did not decode to its {response[day].Records.Length:N0} bytes of records."));
                }
            }
        }

        /// <summary>
        /// Finds which of a day's decoded records fall in the window asked for, as a client does with what a server sent: <c>null</c> for a whole day, all of them; for an hour
        /// those whose filter time is in it, read from <see cref="TransportDay.DayFilterTicks"/> by each record's place in the day
        /// </summary>
        /// <exception cref="InvalidDataException">A block holds more records than the day</exception>
        private static bool[][] FindWindow(TransportDay day, IReadOnlyList<int> firstRecords, IReadOnlyList<int> decodedLengths)
        {
            if(!day.HourStart.HasValue)
            {
                return null;
            }

            long hourStart = day.HourStart.Value.Ticks;
            long hourEnd = hourStart + TimeSpan.TicksPerHour;
            int recordSize = Math.Max(1, day.RecordSize);
            bool[][] inWindow = new bool[decodedLengths.Count][];
            for(int block = 0; block < decodedLengths.Count; ++block)
            {
                int records = decodedLengths[block] / recordSize;
                if(firstRecords[block] + records > day.DayFilterTicks.Count)
                {
                    throw new InvalidDataException(Invariant($"{day.SymbolDay?.Symbol}'s block {block} holds records past the day's {day.DayFilterTicks.Count:N0}."));
                }

                inWindow[block] = new bool[records];
                for(int record = 0; record < records; ++record)
                {
                    long filterTicks = day.DayFilterTicks[firstRecords[block] + record];
                    inWindow[block][record] = filterTicks >= hourStart && filterTicks < hourEnd;
                }
            }

            return inWindow;
        }

        /// <summary>
        /// Puts the records found in the window one after another, the bytes the client keeps, into one array of their size
        /// </summary>
        private static byte[] Keep(int recordSize, IReadOnlyList<ReadOnlyMemory<byte>> decoded, bool[][] inWindow)
        {
            if(inWindow == null)
            {
                return decoded.Count == 1 ? decoded[0].ToArray() : decoded.SelectMany(records => records.ToArray()).ToArray();
            }

            byte[] kept = new byte[inWindow.Sum(block => block.Count(isIn => isIn)) * recordSize];
            int at = 0;
            for(int block = 0; block < decoded.Count; ++block)
            {
                ReadOnlySpan<byte> records = decoded[block].Span;
                for(int record = 0; record < inWindow[block].Length; ++record)
                {
                    if(inWindow[block][record])
                    {
                        records.Slice(record * recordSize, recordSize).CopyTo(kept.AsSpan(at));
                        at += recordSize;
                    }
                }
            }

            return kept;
        }

        private static ReadOnlyMemory<byte>[] AsMemory(byte[][] decoded)
        {
            return decoded.Select(records => (ReadOnlyMemory<byte>)records).ToArray();
        }

        private static ulong EventTime(ReadOnlySpan<byte> records, int recordStart)
        {
            return BinaryPrimitives.ReadUInt64LittleEndian(records.Slice(recordStart + EventTimeOffset));
        }

        /// <summary>
        /// Sends a response as a stream at each level and as blocks, checks every decode, and counts what each took when asked
        /// </summary>
        /// <returns>The bytes of the response's records</returns>
        private int Send(IReadOnlyList<TransportDay> response, bool count)
        {
            byte[] stream = MergeByTime(response);
            byte[] compressed = new byte[Compressor.GetCompressBound(stream.Length)];
            byte[] decompressed = new byte[stream.Length];
            for(int index = 0; index < this.levels.Length; ++index)
            {
                long start = Stopwatch.GetTimestamp();
                int compressedLength = this.compressors[index].Wrap(stream, compressed);
                long encoded = Stopwatch.GetTimestamp();
                int decompressedLength = this.decompressor.Unwrap(compressed.AsSpan(0, compressedLength), decompressed);
                long decoded = Stopwatch.GetTimestamp();
                if(decompressedLength != stream.Length || !decompressed.AsSpan().SequenceEqual(stream))
                {
                    throw new InvalidDataException(Invariant($"A stream at zstd level {this.levels[index]} did not decode to its {stream.Length:N0} bytes."));
                }

                if(count)
                {
                    this.Count(index, compressedLength, encoded - start, decoded - encoded);
                }
            }

            // each response starts with the next choice, so none always runs first, on cold caches, or last, on warm ones
            for(int sent = 0; sent < BlockChoices.Length; ++sent)
            {
                this.SendBlocks(response, (this.responses + sent) % BlockChoices.Length, count);
            }

            return stream.Length;
        }

        /// <summary>
        /// Encodes each symbol-day's slices into blocks under one of <see cref="BlockChoices"/>, as compaction does, decodes them back, and checks them
        /// </summary>
        private void SendBlocks(IReadOnlyList<TransportDay> response, int choice, bool count)
        {
            List<ReadOnlyMemory<byte>> slices = new();
            foreach(TransportDay day in response)
            {
                int sliceStart = 0;
                foreach(int sliceRecordCount in day.SliceRecordCounts)
                {
                    slices.Add(day.Records.Slice(sliceStart, sliceRecordCount * day.RecordSize));
                    sliceStart += sliceRecordCount * day.RecordSize;
                }
            }

            byte[][] blocks = new byte[slices.Count][];
            byte[][] decoded = new byte[slices.Count][];
            long start = Stopwatch.GetTimestamp();
            for(int index = 0; index < slices.Count; ++index)
            {
                blocks[index] = DbnBlock.FromRecords(slices[index].Span, this.wordTransforms, DbnBlock.CompressionLevel, BlockChoices[choice]);
            }

            long encoded = Stopwatch.GetTimestamp();
            for(int index = 0; index < blocks.Length; ++index)
            {
                decoded[index] = DbnBlock.Decode(blocks[index]);
            }

            long end = Stopwatch.GetTimestamp();
            for(int index = 0; index < slices.Count; ++index)
            {
                if(!decoded[index].AsSpan().SequenceEqual(slices[index].Span))
                {
                    throw new InvalidDataException(Invariant($"A block did not decode to its slice's {slices[index].Length:N0} bytes."));
                }
            }

            if(count)
            {
                int encoding = this.levels.Length + choice;
                this.Count(encoding, blocks.Sum(block => (long)block.Length), encoded - start, end - encoded);
                this.blocks[encoding] += blocks.Length;
                this.zstdBlocks[encoding] += blocks.Count(block => block[0] == (byte)DbnBlockEncoding.Zstd);
            }
        }

        /// <summary>
        /// Makes the buffer a day file decodes into, of the DBN size its frame states; a frame 1.9 or earlier wrote states none, so it is decoded once here to find the size
        /// </summary>
        private byte[] NewDecodeBuffer(byte[] file)
        {
            ulong? stated = ZstdFrame.GetStatedContentSize(file);
            if(stated.HasValue)
            {
                return new byte[checked((int)stated.Value)];
            }

            using(MemoryStream compressed = new(file, writable: false))
            using(DecompressionStream decompressing = new(compressed))
            using(MemoryStream dbn = new())
            {
                decompressing.CopyTo(dbn);
                return new byte[dbn.Length];
            }
        }

        private int IndexOf(string storedModel)
        {
            return this.levels.Length + BlockChoices.Length + Array.IndexOf(StoredModels, storedModel);
        }

        private void Count(int encoding, long encodedBytes, long encodeTicks, long decodeTicks)
        {
            this.bytes[encoding] += encodedBytes;
            this.encodeTicks[encoding] += encodeTicks;
            this.decodeTicks[encoding] += decodeTicks;
        }
    }
}
