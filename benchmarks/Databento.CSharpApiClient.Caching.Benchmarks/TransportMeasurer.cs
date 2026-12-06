using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

using Databento.CSharpApiClient.Caching.Archive.DbnPack;

using ZstdSharp;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// Sends responses both ways and adds up what each took, on the calling thread: as a stream, the response's records merged by time and compressed whole with zstd at each level, and as blocks,
    /// each symbol-day's slices encoded as compaction encodes them, at zstd level 3, under each <see cref="DbnBlockEncodingChoice"/>. Every response is decoded back and checked to hold exactly
    /// its records.
    /// Only records are sent: a response's metadata, once for a stream and once a symbol-day for blocks, is left out of both. Each level keeps one compressor, and the decodes one decompressor,
    /// as blocks keep pooled ones, so no encode or decode pays for setting one up.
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

        private static readonly DbnBlockEncodingChoice[] BlockChoices = Enum.GetValues<DbnBlockEncodingChoice>();

        private readonly int[] levels;

        private readonly Compressor[] compressors;

        private readonly Decompressor decompressor = new();

        private readonly DbnWordTransform[] wordTransforms;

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

        private bool sentStored;

        private int skippedStored;

        private int responses;

        private int minSymbolDays;

        private int maxSymbolDays;

        private long records;

        private long recordBytes;

        /// <param name="levels">The zstd levels to compress a stream at, reported in ascending order</param>
        /// <param name="wordTransforms">The schema's transforms, as compaction writes its blocks with</param>
        public TransportMeasurer(IReadOnlyList<int> levels, DbnWordTransform[] wordTransforms)
        {
            this.levels = levels.Order().ToArray();
            this.compressors = this.levels.Select(level => new Compressor(level)).ToArray();
            this.wordTransforms = wordTransforms;
            int encodings = this.levels.Length + BlockChoices.Length + 1;
            this.bytes = new long[encodings];
            this.encodeTicks = new long[encodings];
            this.decodeTicks = new long[encodings];
            this.blocks = new long[encodings];
            this.zstdBlocks = new long[encodings];
            this.excessRecordBytes = new long[encodings];
            this.keptRecordBytes = new long[encodings];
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
            for(int index = 0; index < (this.sentStored || this.skippedStored > 0 ? this.bytes.Length : stored); ++index)
            {
                result.Encodings.Add(new TransportEncodingResult
                {
                    Encoding = index < this.levels.Length ? Invariant($"zstd {this.levels[index]}")
                        : index < stored ? Invariant($"DbnBlock {BlockChoices[index - this.levels.Length]}")
                        : Stored,
                    Bytes = this.bytes[index],
                    EncodeMs = this.encodeTicks[index] * 1000.0 / Stopwatch.Frequency,
                    DecodeMs = this.decodeTicks[index] * 1000.0 / Stopwatch.Frequency,
                    Blocks = this.blocks[index],
                    ZstdBlocks = this.zstdBlocks[index],
                    ExcessRecordBytes = this.excessRecordBytes[index],
                    KeptRecordBytes = this.keptRecordBytes[index],
                    SkippedResponses = index == stored ? this.skippedStored : 0,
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

                inWindow[day] = FindWindow(response[day], reads[day], decoded[day]);
            }

            long end = Stopwatch.GetTimestamp();
            long decodedBytes = 0;
            long keptBytes = 0;
            for(int day = 0; day < response.Count; ++day)
            {
                byte[] kept = Keep(response[day].RecordSize, decoded[day], inWindow[day]);
                if(!kept.AsSpan().SequenceEqual(response[day].Records.Span))
                {
                    throw new InvalidDataException(Invariant($"{response[day].SymbolDay?.Symbol}'s stored blocks did not give back its {response[day].Records.Length:N0} bytes of records."));
                }

                decodedBytes += decoded[day].Sum(records => (long)records.Length);
                keptBytes += kept.Length;
            }

            if(count)
            {
                int encoding = this.levels.Length + BlockChoices.Length;
                this.sentStored = true;
                this.Count(encoding, reads.Sum(read => read.SliceBlocks.Sum(block => (long)block.Length)), readTicks, end - start);
                this.blocks[encoding] += reads.Sum(read => read.SliceBlocks.Count);
                this.zstdBlocks[encoding] += reads.Sum(read => read.SliceBlocks.Count(block => block.Span[0] == (byte)DbnBlockEncoding.Zstd));
                this.excessRecordBytes[encoding] += decodedBytes - keptBytes;
                this.keptRecordBytes[encoding] += keptBytes;
            }
        }

        /// <summary>
        /// Counts a response whose stored blocks could not be sent, as a symbol-day of it is in no DbnPack file of the cache
        /// </summary>
        public void SkipStored()
        {
            this.skippedStored++;
        }

        public void Dispose()
        {
            foreach(Compressor compressor in this.compressors)
            {
                compressor.Dispose();
            }

            this.decompressor.Dispose();
        }

        /// <summary>
        /// Finds which of a day's decoded records fall in the window asked for, as a client does with what a server sent: <c>null</c> for a whole day, all of them; for an hour
        /// those whose filter time is in it, read from <see cref="TransportDay.DayFilterTicks"/> by each record's place in the day
        /// </summary>
        /// <exception cref="InvalidDataException">A block holds more records than the day</exception>
        private static bool[][] FindWindow(TransportDay day, StoredRead read, byte[][] decoded)
        {
            if(!day.HourStart.HasValue)
            {
                return null;
            }

            long hourStart = day.HourStart.Value.Ticks;
            long hourEnd = hourStart + TimeSpan.TicksPerHour;
            int recordSize = Math.Max(1, day.RecordSize);
            bool[][] inWindow = new bool[decoded.Length][];
            for(int block = 0; block < decoded.Length; ++block)
            {
                int records = decoded[block].Length / recordSize;
                if(read.FirstRecords[block] + records > day.DayFilterTicks.Count)
                {
                    throw new InvalidDataException(Invariant($"{day.SymbolDay?.Symbol}'s block {block} holds records past the day's {day.DayFilterTicks.Count:N0}."));
                }

                inWindow[block] = new bool[records];
                for(int record = 0; record < records; ++record)
                {
                    long filterTicks = day.DayFilterTicks[read.FirstRecords[block] + record];
                    inWindow[block][record] = filterTicks >= hourStart && filterTicks < hourEnd;
                }
            }

            return inWindow;
        }

        /// <summary>
        /// Puts the records found in the window one after another, the bytes the client keeps
        /// </summary>
        private static byte[] Keep(int recordSize, byte[][] decoded, bool[][] inWindow)
        {
            if(inWindow == null)
            {
                return decoded.Length == 1 ? decoded[0] : decoded.SelectMany(records => records).ToArray();
            }

            List<byte> kept = new();
            for(int block = 0; block < decoded.Length; ++block)
            {
                for(int record = 0; record < inWindow[block].Length; ++record)
                {
                    if(inWindow[block][record])
                    {
                        kept.AddRange(decoded[block].AsSpan(record * recordSize, recordSize));
                    }
                }
            }

            return kept.ToArray();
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

        private void Count(int encoding, long encodedBytes, long encodeTicks, long decodeTicks)
        {
            this.bytes[encoding] += encodedBytes;
            this.encodeTicks[encoding] += encodeTicks;
            this.decodeTicks[encoding] += decodeTicks;
        }
    }
}
