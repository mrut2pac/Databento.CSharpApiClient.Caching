// Ignore Spelling: Cbbo Bbo Ohlcv

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive.DbnPack;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.DataModel;

using static Databento.CSharpApiClient.Caching.Archive.DbnPack.DbnWordTransform;

namespace Databento.CSharpApiClient.Caching.Archive
{
    /// <summary>
    /// Writes the cache's archive files in the <see cref="ArchiveFormat.DbnPack"/> format, version <c>DBNPK02</c>: each symbol-day's
    /// records encoded as the DBN its day file holds, its header kept as a block and its records cut into time slices by the schema's
    /// filter time, each slice a block (see <see cref="DbnBlock"/>), and the file's identity (its dataset, schema, group, month and build)
    /// kept as its index's metadata, so the file says what it holds wherever it is copied. A record's filter time is the time the cache
    /// trims a range by, <c>ts_recv</c> or <c>ts_event</c> (see <see cref="DayFileFormat{TSource, TRecord}.GetFilterTime"/>). The format itself knows nothing of the cache; this class and
    /// <see cref="DbnPackArchiveReader{TSource, TRecord}"/> are where the two meet.
    /// </summary>
    internal static class DbnPackArchive
    {
        /// <summary>
        /// The transforms of a CBBO (consolidated best bid and offer) record's ten words, measured on real cbbo-1s and cbbo-1m days, by word:
        /// 0 header (length, record type, publisher, instrument): none; 1 <c>ts_event</c>: delta; 2 <c>price</c>: zigzag; 3 size, action,
        /// side, flags, depth: none; 4 <c>ts_recv</c>: delta; 5 <c>ts_in_delta</c>, <c>sequence</c>: none; 6 <c>bid_px</c>: zigzag;
        /// 7 <c>ask_px</c>: zigzag; 8 <c>bid_sz</c>, <c>ask_sz</c>: none; 9 <c>bid_pb</c>, <c>ask_pb</c>: none
        /// </summary>
        internal static readonly DbnWordTransform[] CbboWordTransforms = { None, Delta, ZigzagDelta, None, Delta, None, ZigzagDelta, ZigzagDelta, None, None };

        /// <summary>
        /// The transforms of a BBO (best bid and offer) record's ten words, measured on real bbo-1m days: as CBBO's, but word 5,
        /// <c>ts_in_delta</c> and <c>sequence</c>: delta
        /// </summary>
        internal static readonly DbnWordTransform[] BboWordTransforms = { None, Delta, ZigzagDelta, None, Delta, Delta, ZigzagDelta, ZigzagDelta, None, None };

        /// <summary>
        /// The transforms of a TCBBO (trade with the consolidated best bid and offer) record's ten words, measured on real tcbbo days: as
        /// CBBO's, but word 0, the header, and word 9, the publishers: delta
        /// </summary>
        internal static readonly DbnWordTransform[] TcbboWordTransforms = { Delta, Delta, ZigzagDelta, None, Delta, None, ZigzagDelta, ZigzagDelta, None, Delta };

        /// <summary>
        /// The transforms of a trade's six words, measured on real trades days, by word: 0 header: delta; 1 <c>ts_event</c>: zigzag, as
        /// trades come out of order; 2 <c>price</c>: zigzag; 3 size, action, side, flags, depth: delta; 4 <c>ts_recv</c>: delta;
        /// 5 <c>ts_in_delta</c>, <c>sequence</c>: delta
        /// </summary>
        internal static readonly DbnWordTransform[] TradeWordTransforms = { Delta, ZigzagDelta, ZigzagDelta, Delta, Delta, Delta };

        /// <summary>
        /// The transforms of an OHLCV (open, high, low, close, volume) record's seven words, measured on real ohlcv-1s days, by word:
        /// 0 header: delta; 1 <c>ts_event</c>: delta; 2-5 <c>open</c>, <c>high</c>, <c>low</c>, <c>close</c>: zigzag; 6 <c>volume</c>: none
        /// </summary>
        internal static readonly DbnWordTransform[] OhlcvWordTransforms = { Delta, Delta, ZigzagDelta, ZigzagDelta, ZigzagDelta, ZigzagDelta, None };

        /// <summary>
        /// The transforms of a statistics record's ten words: none on every word, as a symbol-day of statistics holds a record or a few, which
        /// a difference cannot shrink
        /// </summary>
        internal static readonly DbnWordTransform[] StatisticsWordTransforms = { None, None, None, None, None, None, None, None, None, None };

        /// <summary>
        /// Where a DBN header keeps its version: after "DBN"
        /// </summary>
        private const int DbnVersionOffset = 3;

        /// <summary>
        /// Each cached schema's transforms, by Databento's name of the schema
        /// </summary>
        private static readonly Dictionary<string, DbnWordTransform[]> WordTransformsBySchema = new(StringComparer.Ordinal)
        {
            [Schema.ConsolidatedBBO1Sec] = CbboWordTransforms,
            [Schema.ConsolidatedBBO1Min] = CbboWordTransforms,
            [Schema.Bbo1Sec] = BboWordTransforms,
            [Schema.Bbo1Min] = BboWordTransforms,
            [Schema.Tcbbo] = TcbboWordTransforms,
            [Schema.Trades] = TradeWordTransforms,
            [Schema.Ohlcv1Sec] = OhlcvWordTransforms,
            [Schema.Ohlcv1Min] = OhlcvWordTransforms,
            [Schema.Ohlcv1Hour] = OhlcvWordTransforms,
            [Schema.Ohlcv1Day] = OhlcvWordTransforms,
            [Schema.OhlcvEod] = OhlcvWordTransforms,
            [Schema.Statistics] = StatisticsWordTransforms,
        };

        /// <summary>
        /// Writes a file of the symbol-days, which must come in <paramref name="order"/>, the order their blocks are written in
        /// </summary>
        /// <typeparam name="TSource">Record interface</typeparam>
        /// <typeparam name="TRecord">Record type of the schema's day files</typeparam>
        /// <param name="dbnPackStream">Writable stream, positioned where the file starts; left open</param>
        /// <param name="dayFileFormat">The schema's day files</param>
        /// <param name="identity">What the file is; its format must be DbnPack</param>
        /// <param name="order">The order the symbol-days come in</param>
        /// <param name="symbolDays">The symbol-days, each in the file's month, in <paramref name="order"/>, none twice</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The index of the file written</returns>
        /// <exception cref="ArgumentException">The identity is of another format, or a symbol-day comes out of order or twice</exception>
        /// <exception cref="InvalidDataException">A record holds a value DBN cannot hold</exception>
        public static Task<ArchiveIndex> WriteAsync<TSource, TRecord>(Stream dbnPackStream, DayFileFormat<TSource, TRecord> dayFileFormat, ArchiveFileIdentity identity, DbnBlockOrder order, IAsyncEnumerable<ArchiveSymbolDay<TSource>> symbolDays, CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            ArgumentNullException.ThrowIfNull(symbolDays);
            return WriteAsync(dbnPackStream, dayFileFormat, identity, order, ToEncodedDaysAsync(symbolDays, cancellationToken), cancellationToken);
        }

        /// <summary>
        /// Writes a file of the symbol-days, each encoded from its records or copied as the blocks of another file; they must come in
        /// <paramref name="order"/>, the order their blocks are written in
        /// </summary>
        /// <typeparam name="TSource">Record interface</typeparam>
        /// <typeparam name="TRecord">Record type of the schema's day files</typeparam>
        /// <param name="dbnPackStream">Writable stream, positioned where the file starts; left open</param>
        /// <param name="dayFileFormat">The schema's day files</param>
        /// <param name="identity">What the file is; its format must be DbnPack</param>
        /// <param name="order">The order the symbol-days come in</param>
        /// <param name="symbolDays">The symbol-days, each in the file's month, in <paramref name="order"/>, none twice; a copied day's blocks
        /// as <see cref="IsAsWrittenNow"/> accepts them, of the slice length the schema gets</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The index of the file written</returns>
        /// <exception cref="ArgumentException">The identity is of another format, or a symbol-day comes out of order or twice</exception>
        /// <exception cref="InvalidDataException">A record holds a value DBN cannot hold</exception>
        public static async Task<ArchiveIndex> WriteAsync<TSource, TRecord>(Stream dbnPackStream, DayFileFormat<TSource, TRecord> dayFileFormat, ArchiveFileIdentity identity, DbnBlockOrder order, IAsyncEnumerable<DbnPackArchiveDay<TSource>> symbolDays, CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            ArgumentNullException.ThrowIfNull(dayFileFormat);
            ArgumentNullException.ThrowIfNull(identity);
            if(identity.Format != ArchiveFormat.DbnPack)
            {
                throw new ArgumentException(Invariant($"A DbnPack file cannot be of format {identity.Format}."), nameof(identity));
            }

            List<ArchiveIndexEntry> entries = new();
            DbnPackSliceLength sliceLength = GetSliceLength(dayFileFormat.Schema);
            await DbnPackFile.WriteAsync(dbnPackStream, ToIdentityJson(identity), ToDbnPackOrder(order), sliceLength, EncodeDbnPackDaysAsync(dayFileFormat, identity, sliceLength, symbolDays, entries, cancellationToken), cancellationToken).ConfigureAwait(false);
            return new ArchiveIndex(identity, entries);
        }

        /// <summary>
        /// Gets the <see cref="DbnPackOrder"/> the format writes for the <see cref="DbnBlockOrder"/> the compactor's options name
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">No such order</exception>
        public static DbnPackOrder ToDbnPackOrder(DbnBlockOrder order)
        {
            return order switch
            {
                DbnBlockOrder.BySymbolThenDay => DbnPackOrder.BySymbolThenDay,
                DbnBlockOrder.ByDayThenSymbol => DbnPackOrder.ByDayThenSymbol,
                _ => throw new ArgumentOutOfRangeException(nameof(order), order, "No such block order."),
            };
        }

        /// <summary>
        /// Gets how much of a day a schema's slice blocks hold: 15 minutes for the 1-second schemas, whose days are large and often read
        /// in part, a whole day for the rest
        /// </summary>
        internal static DbnPackSliceLength GetSliceLength(string schema)
        {
            return schema == Schema.ConsolidatedBBO1Sec || schema == Schema.Bbo1Sec || schema == Schema.Ohlcv1Sec
                ? DbnPackSliceLength.FifteenMinutes
                : DbnPackSliceLength.Day;
        }

        /// <summary>
        /// Gets the transforms a schema's records are written with, measured on real data; none for a schema not in the table, whose blocks
        /// then take zigzag delta on every word
        /// </summary>
        internal static DbnWordTransform[] GetWordTransforms(string schema)
        {
            return WordTransformsBySchema.TryGetValue(schema, out DbnWordTransform[] wordTransforms) ? wordTransforms : Array.Empty<DbnWordTransform>();
        }

        /// <summary>
        /// Gets the identity as the index's metadata keeps it: the cache's index JSON of the identity, with no symbol-days
        /// </summary>
        internal static string ToIdentityJson(ArchiveFileIdentity identity)
        {
            return new ArchiveIndex(identity, Array.Empty<ArchiveIndexEntry>()).ToJson();
        }

        /// <summary>
        /// Cuts a symbol-day's DBN into its header block and a block per slice that has records. A record goes into the slice its filter
        /// time falls in, or into the slice of the record before it when that one is later, so the slices stay in order and put one after
        /// another give back the exact DBN; a slice holding such a record says so. A record of no filter time stays with the record before.
        /// </summary>
        /// <exception cref="InvalidDataException">The DBN holds other records than those given</exception>
        internal static DbnPackDay SliceDay<TSource, TRecord>(DayFileFormat<TSource, TRecord> dayFileFormat, string symbol, DateTime date, IReadOnlyList<TRecord> records, byte[] dbnBytes, DbnPackSliceLength sliceLength)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            int recordsOffset = DbnBlock.FindRecordsOffset(dbnBytes);
            byte[] headerBlock = DbnBlock.FromBytesAsTheyAre(dbnBytes.AsSpan(0, recordsOffset));
            DbnWordTransform[] wordTransforms = GetWordTransforms(dayFileFormat.Schema);
            long sliceTicks = DbnPackSliceLengths.GetDuration(sliceLength).Ticks;
            int lastSlice = DbnPackSliceLengths.GetSliceCount(sliceLength) - 1;
            long dayStartTicks = date.Date.Ticks;
            List<DbnPackSlice> slices = new();
            int at = recordsOffset;
            int sliceStart = recordsOffset;
            int sliceRecordCount = 0;
            int currentSlice = -1;
            bool holdsEarlierRecords = false;
            foreach(TRecord record in records)
            {
                int recordLength = at < dbnBytes.Length ? dbnBytes[at] * 4 : 0;
                if(recordLength == 0 || recordLength > dbnBytes.Length - at)
                {
                    throw new InvalidDataException(Invariant($"{symbol} {date:yyyy-MM-dd}'s DBN holds fewer records than its {records.Count}."));
                }

                DateTime? filterTime = dayFileFormat.GetFilterTime(record);
                int naturalSlice = !filterTime.HasValue ? int.MinValue
                    : filterTime.Value.Ticks < dayStartTicks ? -1
                    : (int)Math.Min((filterTime.Value.Ticks - dayStartTicks) / sliceTicks, lastSlice);
                int slice = Math.Max(Math.Max(currentSlice, 0), naturalSlice);
                if(slice != currentSlice && sliceRecordCount > 0)
                {
                    slices.Add(new DbnPackSlice(currentSlice, sliceRecordCount, holdsEarlierRecords, DbnBlock.FromRecords(dbnBytes.AsSpan(sliceStart, at - sliceStart), wordTransforms)));
                    sliceStart = at;
                    sliceRecordCount = 0;
                    holdsEarlierRecords = false;
                }

                currentSlice = slice;
                holdsEarlierRecords |= filterTime.HasValue && naturalSlice < slice;
                ++sliceRecordCount;
                at += recordLength;
            }

            if(at != dbnBytes.Length)
            {
                throw new InvalidDataException(Invariant($"{symbol} {date:yyyy-MM-dd}'s DBN holds more records than its {records.Count}."));
            }

            if(sliceRecordCount > 0)
            {
                slices.Add(new DbnPackSlice(currentSlice, sliceRecordCount, holdsEarlierRecords, DbnBlock.FromRecords(dbnBytes.AsSpan(sliceStart, at - sliceStart), wordTransforms)));
            }

            return new DbnPackDay(symbol, date.Day, headerBlock, slices);
        }

        /// <summary>
        /// Gets whether a symbol-day's blocks are as compaction writes them today, so a new file can copy them as they are rather than
        /// encode the day again: its header block a DBN header alone, in plain zstd and of the DBN version day files are written in, and
        /// each slice in encoding 2 or plain zstd. The slice length and the transforms are the file's and each block's own; neither is
        /// looked at here. Only the header block is decoded.
        /// </summary>
        /// <exception cref="InvalidDataException">The header block does not decode</exception>
        internal static bool IsAsWrittenNow(DbnPackDay day)
        {
            ArgumentNullException.ThrowIfNull(day);
            if(day.HeaderBlock.IsEmpty || day.HeaderBlock.Span[0] != (byte)DbnBlockEncoding.Zstd)
            {
                return false;
            }

            foreach(DbnPackSlice slice in day.Slices)
            {
                if(slice.Block.IsEmpty || (slice.Block.Span[0] != (byte)DbnBlockEncoding.Zstd && slice.Block.Span[0] != (byte)DbnBlockEncoding.WordTransformShuffleZstd))
                {
                    return false;
                }
            }

            // "DBN" and the version, then the metadata; a header block holds no record
            byte[] header = DbnBlock.Decode(day.HeaderBlock.Span);
            return header.Length > DbnVersionOffset && header[DbnVersionOffset] == DayFile.DbnVersion && DbnBlock.FindRecordsOffset(header) == header.Length;
        }

        private static async IAsyncEnumerable<DbnPackDay> EncodeDbnPackDaysAsync<TSource, TRecord>(DayFileFormat<TSource, TRecord> dayFileFormat, ArchiveFileIdentity identity, DbnPackSliceLength sliceLength, IAsyncEnumerable<DbnPackArchiveDay<TSource>> symbolDays, List<ArchiveIndexEntry> entries, [EnumeratorCancellation] CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            await foreach(DbnPackArchiveDay<TSource> symbolDay in symbolDays.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                if(symbolDay.Date.Year != identity.Year || symbolDay.Date.Month != identity.Month)
                {
                    throw new ArgumentException(Invariant($"{symbolDay.Symbol} {symbolDay.Date:yyyy-MM-dd} is not in {identity.Year}-{identity.Month:00}, the month of the file."), nameof(symbolDays));
                }

                if(symbolDay.CopiedBlocks != null)
                {
                    if(symbolDay.CopiedSliceLength != sliceLength)
                    {
                        throw new ArgumentException(Invariant($"{symbolDay.Symbol} {symbolDay.Date:yyyy-MM-dd}'s blocks are of {symbolDay.CopiedSliceLength} slices, the file's {sliceLength}."), nameof(symbolDays));
                    }

                    entries.Add(new ArchiveIndexEntry(symbolDay.Symbol, symbolDay.Date.Day, symbolDay.RecordCount));
                    yield return symbolDay.CopiedBlocks;
                    continue;
                }

                // the day files' records are the DBN record type, read from day files or from an archive file
                TRecord[] records = symbolDay.Records.Cast<TRecord>().ToArray();
                byte[] dbnBytes = await DayFile.EncodeDbnAsync(dayFileFormat, identity.Dataset, symbolDay.Symbol, symbolDay.Date, records, cancellationToken).ConfigureAwait(false);
                entries.Add(new ArchiveIndexEntry(symbolDay.Symbol, symbolDay.Date.Day, records.Length));
                yield return SliceDay(dayFileFormat, symbolDay.Symbol, symbolDay.Date, records, dbnBytes, sliceLength);
            }
        }

        private static async IAsyncEnumerable<DbnPackArchiveDay<TSource>> ToEncodedDaysAsync<TSource>(IAsyncEnumerable<ArchiveSymbolDay<TSource>> symbolDays, [EnumeratorCancellation] CancellationToken cancellationToken)
            where TSource : class, IRecord
        {
            await foreach(ArchiveSymbolDay<TSource> symbolDay in symbolDays.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                yield return DbnPackArchiveDay<TSource>.Encoded(symbolDay);
            }
        }
    }

    /// <summary>
    /// A symbol-day for <see cref="DbnPackArchive"/> to write: its records, to encode, or the blocks of an archive file that holds it, to
    /// copy as they are
    /// </summary>
    /// <typeparam name="TSource">Record interface</typeparam>
    internal sealed class DbnPackArchiveDay<TSource>
        where TSource : class, IRecord
    {
        private DbnPackArchiveDay(string symbol, DateTime date, ArchiveSymbolDay<TSource> encodedDay, DbnPackDay copiedBlocks, DbnPackSliceLength copiedSliceLength, int recordCount)
        {
            this.CopiedSliceLength = copiedSliceLength;
            this.Symbol = symbol;
            this.Date = date.Date;
            this.EncodedDay = encodedDay;
            this.CopiedBlocks = copiedBlocks;
            this.RecordCount = recordCount;
        }

        /// <summary>
        /// Gets the Databento raw symbol.
        /// </summary>
        public string Symbol { get; }

        /// <summary>
        /// Gets the UTC day.
        /// </summary>
        public DateTime Date { get; }

        /// <summary>
        /// Gets the day to encode, with its records; <c>null</c> for a copied day.
        /// </summary>
        public ArchiveSymbolDay<TSource> EncodedDay { get; }

        /// <summary>
        /// Gets the records to encode; <c>null</c> for a copied day.
        /// </summary>
        public TSource[] Records => this.EncodedDay?.Records;

        /// <summary>
        /// Gets the blocks to copy; <c>null</c> for a day to encode.
        /// </summary>
        public DbnPackDay CopiedBlocks { get; }

        /// <summary>
        /// Gets the slice length of the file the blocks were copied from; 0 for a day to encode.
        /// </summary>
        public DbnPackSliceLength CopiedSliceLength { get; }

        /// <summary>
        /// Gets how many records the day holds: its records, or its slices' counts.
        /// </summary>
        public int RecordCount { get; }

        /// <summary>
        /// Gets a day to encode from its records
        /// </summary>
        public static DbnPackArchiveDay<TSource> Encoded(ArchiveSymbolDay<TSource> symbolDay)
        {
            ArgumentNullException.ThrowIfNull(symbolDay);
            return new DbnPackArchiveDay<TSource>(symbolDay.Symbol, symbolDay.Date, symbolDay, null, 0, symbolDay.Records.Length);
        }

        /// <summary>
        /// Gets a day to copy as its blocks, read from another file of the same schema, whose slices are of the length given
        /// </summary>
        /// <exception cref="ArgumentException">The blocks are of another symbol-day</exception>
        public static DbnPackArchiveDay<TSource> Copied(string symbol, DateTime date, DbnPackDay blocks, DbnPackSliceLength sliceLength)
        {
            ArgumentException.ThrowIfNullOrEmpty(symbol);
            ArgumentNullException.ThrowIfNull(blocks);
            if(!string.Equals(blocks.Symbol, symbol, StringComparison.Ordinal) || blocks.Day != date.Day)
            {
                throw new ArgumentException(Invariant($"The blocks of {blocks.Symbol} day {blocks.Day} are not {symbol} {date:yyyy-MM-dd}'s."), nameof(blocks));
            }

            return new DbnPackArchiveDay<TSource>(symbol, date, null, blocks, sliceLength, blocks.Slices.Sum(slice => slice.RecordCount));
        }
    }

    /// <summary>
    /// Reads symbol-days from an open <see cref="ArchiveFormat.DbnPack"/> archive file of the cache, of either version, its records parsed
    /// from each block's DBN as a day file's are: a day's slices decoded and parsed in parallel, up to a cap per read, and a read of a range
    /// only the slices it covers. Reads take no lock, so concurrent callers share one reader.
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
        /// Gets about how many bytes of heap the open file keeps: the DbnPack index of where each block sits, and the cache's
        /// <see cref="ArchiveIndex"/> of the same symbol-days.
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
        public static DbnPackArchiveReader<TSource, TRecord> Over(DbnPackFileHandle handle, DbnPackIndex dbnPackIndex, ArchiveIndex index, DayFileFormat<TSource, TRecord> dayFileFormat, int maxSliceDecodesPerRead)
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
        /// Gets about how many bytes of heap a DbnPack file's indexes keep: its DbnPack index of where each block sits, and the cache's
        /// <see cref="ArchiveIndex"/> of the same symbol-days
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
            ArchiveFileIdentity identity = this.Index.Identity;
            if(date.Year != identity.Year || date.Month != identity.Month)
            {
                throw new ArgumentException(Invariant($"{date:yyyy-MM-dd} is not in {identity.Year}-{identity.Month:00}, the month of this file."), nameof(date));
            }

            if(!this.Index.TryLocate(symbol, date.Day, out _))
            {
                return null;
            }

            (int firstSlice, int lastSlice) = this.GetSlices(date, range);
            DbnPackDayBlocks dayBlocks = await this.reader.ReadBlocksAsync(symbol, date.Day, firstSlice, lastSlice, CancellationToken.None).ConfigureAwait(false);
            byte[] headerDbnBytes = DbnBlock.Decode(dayBlocks.HeaderBlock.Span);
            TRecord[][] sliceRecords = new TRecord[Math.Max(1, dayBlocks.SliceBlocks.Count)][];
            if(dayBlocks.SliceBlocks.Count == 0)
            {
                // a DBNPK01 day, whole in its one block, or a DBNPK02 day of no records in the range
                sliceRecords[0] = await this.ParseAsync(symbol, date, headerDbnBytes, ReadOnlyMemory<byte>.Empty).ConfigureAwait(false);
            }
            else if(dayBlocks.SliceBlocks.Count == 1 || this.maxSliceDecodesPerRead == 1)
            {
                for(int i = 0; i < dayBlocks.SliceBlocks.Count; ++i)
                {
                    sliceRecords[i] = await this.ParseAsync(symbol, date, headerDbnBytes, DbnBlock.Decode(dayBlocks.SliceBlocks[i].Span)).ConfigureAwait(false);
                }
            }
            else
            {
                ParallelOptions parallelOptions = new() { MaxDegreeOfParallelism = this.maxSliceDecodesPerRead };
                await Parallel.ForEachAsync(Enumerable.Range(0, dayBlocks.SliceBlocks.Count), parallelOptions, async (i, _) =>
                {
                    sliceRecords[i] = await this.ParseAsync(symbol, date, headerDbnBytes, DbnBlock.Decode(dayBlocks.SliceBlocks[i].Span)).ConfigureAwait(false);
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
        /// Reads a symbol-day's blocks, undecoded, for compaction to copy into a new file as they are: only when the file is a
        /// <c>DBNPK02</c> file of the slice length the schema gets today, and the day's blocks are as compaction writes them today
        /// (<see cref="DbnPackArchive.IsAsWrittenNow"/>)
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
                this.CheckMonth(date);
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
            this.CheckMonth(date);
            return this.reader.ReadDayAsync(symbol, date.Day, cancellationToken);
        }

        private void CheckMonth(DateTime date)
        {
            ArchiveFileIdentity identity = this.Index.Identity;
            if(date.Year != identity.Year || date.Month != identity.Month)
            {
                throw new ArgumentException(Invariant($"{date:yyyy-MM-dd} is not in {identity.Year}-{identity.Month:00}, the month of this file."), nameof(date));
            }
        }

        /// <inheritdoc/>
        public ValueTask DisposeAsync()
        {
            this.reader.Dispose();
            return ValueTask.CompletedTask;
        }

        /// <summary>
        /// Gets the slices a range covers: those its start and end fall in, and those between; all of them for no range, or a file of
        /// whole-day blocks
        /// </summary>
        private (int FirstSlice, int LastSlice) GetSlices(DateTime date, ArchiveTimeRange? range)
        {
            DbnPackSliceLength sliceLength = this.reader.Index.SliceLength;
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
        /// Parses the records of a DBN made of a day's header and the records of one of its slices, or of the header block alone when it
        /// holds the whole day
        /// </summary>
        /// <exception cref="InvalidDataException">The bytes are no DBN of the schema</exception>
        private async Task<TRecord[]> ParseAsync(string symbol, DateTime date, byte[] headerDbnBytes, ReadOnlyMemory<byte> recordBytes)
        {
            byte[] dbnBytes = headerDbnBytes;
            if(!recordBytes.IsEmpty)
            {
                dbnBytes = GC.AllocateUninitializedArray<byte>(headerDbnBytes.Length + recordBytes.Length);
                headerDbnBytes.CopyTo(dbnBytes, 0);
                recordBytes.CopyTo(dbnBytes.AsMemory(headerDbnBytes.Length));
            }

            List<TRecord> records = new();
            using(MemoryStream dbnStream = new(dbnBytes, writable: false))
            {
                try
                {
                    await foreach(TRecord record in this.dayFileFormat.ReadDbn(dbnStream, CancellationToken.None).ConfigureAwait(false))
                    {
                        records.Add(record);
                    }
                }
                catch(EndOfStreamException ex)
                {
                    throw new InvalidDataException(Invariant($"{symbol} {date:yyyy-MM-dd} is no DBN of {this.dayFileFormat.Schema}: {ex.Message}"), ex);
                }
            }

            return records.ToArray();
        }
    }
}
