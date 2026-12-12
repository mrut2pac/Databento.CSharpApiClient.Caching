// Ignore Spelling: Cbbo Bbo Tbbo Ohlcv Mbo Mbp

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
using Databento.CSharpApiClient.DataModel.Dbn;

using static Databento.CSharpApiClient.Caching.Archive.DbnPack.DbnWordTransform;

namespace Databento.CSharpApiClient.Caching.Archive
{
    /// <summary>
    /// Writes the cache's archive files in the <see cref="ArchiveFormat.DbnPack"/> format, version <c>DBNPK02</c>: each symbol-day's records encoded as the DBN its day file holds,
    /// its header kept as a block and its records cut into time slices by the schema's filter time, each slice a block (see <see cref="DbnBlock"/>), and the file's identity
    /// (its dataset, schema, group, month and build) kept as its index's metadata, so the file says what it holds wherever it is copied. A record's filter time is the time the cache trims a range by,
    /// <c>ts_recv</c> or <c>ts_event</c> (see <see cref="DayFileFormat{TSource, TRecord}.GetFilterTime"/>). The format itself knows nothing of the cache;
    /// this class and <see cref="DbnPackArchiveReader{TSource, TRecord}"/> are where the two meet.
    /// </summary>
    internal static class DbnPackArchive
    {
        /// <summary>
        /// The transforms of a CBBO (consolidated best bid and offer) record's ten words, measured on real cbbo-1s and cbbo-1m days, by word: 0 header (length, record type, publisher, instrument):
        /// none; 1 <c>ts_event</c>: delta; 2 <c>price</c>: zigzag; 3 size, action, side, flags, depth: none; 4 <c>ts_recv</c>: delta; 5 <c>ts_in_delta</c>, <c>sequence</c>: none; 6 <c>bid_px</c>:
        /// zigzag; 7 <c>ask_px</c>: zigzag; 8 <c>bid_sz</c>, <c>ask_sz</c>: none; 9 <c>bid_pb</c>, <c>ask_pb</c>: none
        /// </summary>
        internal static readonly DbnWordTransform[] CbboWordTransforms = { None, Delta, ZigzagDelta, None, Delta, None, ZigzagDelta, ZigzagDelta, None, None };

        /// <summary>
        /// The transforms of a BBO (best bid and offer) record's ten words, measured on real bbo-1m days: as CBBO's, but word 5, <c>ts_in_delta</c> and <c>sequence</c>: delta
        /// </summary>
        internal static readonly DbnWordTransform[] BboWordTransforms = { None, Delta, ZigzagDelta, None, Delta, Delta, ZigzagDelta, ZigzagDelta, None, None };

        /// <summary>
        /// The transforms of a TCBBO (trade with the consolidated best bid and offer) record's ten words, measured on real tcbbo days: as CBBO's, but word 0, the header,
        /// and word 9, the publishers: delta
        /// </summary>
        internal static readonly DbnWordTransform[] TcbboWordTransforms = { Delta, Delta, ZigzagDelta, None, Delta, None, ZigzagDelta, ZigzagDelta, None, Delta };

        /// <summary>
        /// The transforms of a trade's six words, measured on real trades days, by word: 0 header: delta; 1 <c>ts_event</c>: zigzag, as trades come out of order; 2 <c>price</c>: zigzag;
        /// 3 size, action, side, flags, depth: delta; 4 <c>ts_recv</c>: delta; 5 <c>ts_in_delta</c>, <c>sequence</c>: delta
        /// </summary>
        internal static readonly DbnWordTransform[] TradeWordTransforms = { Delta, ZigzagDelta, ZigzagDelta, Delta, Delta, Delta };

        /// <summary>
        /// The transforms of a market-by-order record's seven words, measured on a bought day of XLU on XNAS.ITCH, by word: 0 header: delta; 1 <c>ts_event</c>: zigzag;
        /// 2 <c>order_id</c>: zigzag; 3 <c>price</c>: zigzag; 4 size, flags, channel, action, side: none; 5 <c>ts_recv</c>: zigzag; 6 <c>ts_in_delta</c>, <c>sequence</c>: delta
        /// </summary>
        internal static readonly DbnWordTransform[] MboWordTransforms = { Delta, ZigzagDelta, ZigzagDelta, ZigzagDelta, None, ZigzagDelta, Delta };

        /// <summary>
        /// The transforms of a top-level market-by-price record's ten words, measured on a bought day of XLU on XNAS.ITCH, by word: 0 header: delta; 1 <c>ts_event</c>: zigzag;
        /// 2 <c>price</c>: zigzag; 3 size, action, side, flags, depth: none; 4 <c>ts_recv</c>: zigzag; 5 <c>ts_in_delta</c>, <c>sequence</c>: delta; 6 <c>bid_px_00</c>: zigzag;
        /// 7 <c>ask_px_00</c>: zigzag; 8 sizes: zigzag; 9 counts: none
        /// </summary>
        internal static readonly DbnWordTransform[] Mbp1WordTransforms = { Delta, ZigzagDelta, ZigzagDelta, None, ZigzagDelta, Delta, ZigzagDelta, ZigzagDelta, ZigzagDelta, None };

        /// <summary>
        /// The transforms of a ten-level market-by-price record's 46 words, measured on a bought day of XLU on XNAS.ITCH: the event's six words as MBP-1's, the top level's four
        /// as MBP-1's level, and each of levels 1 to 9: prices zigzag, sizes and counts none
        /// </summary>
        internal static readonly DbnWordTransform[] Mbp10WordTransforms = Mbp1WordTransforms
            .Concat(Enumerable.Repeat(new[] { ZigzagDelta, ZigzagDelta, None, None }, 9).SelectMany(level => level))
            .ToArray();

        /// <summary>
        /// The transforms of an OHLCV (open, high, low, close, volume) record's seven words, measured on real ohlcv-1s days, by word: 0 header: delta; 1 <c>ts_event</c>: delta;
        /// 2-5 <c>open</c>, <c>high</c>, <c>low</c>, <c>close</c>: zigzag; 6 <c>volume</c>: none
        /// </summary>
        internal static readonly DbnWordTransform[] OhlcvWordTransforms = { Delta, Delta, ZigzagDelta, ZigzagDelta, ZigzagDelta, ZigzagDelta, None };

        /// <summary>
        /// The transforms of a statistics record's ten words: none on every word, as a symbol-day of statistics holds a record or a few, which a difference cannot shrink
        /// </summary>
        internal static readonly DbnWordTransform[] StatisticsWordTransforms = { None, None, None, None, None, None, None, None, None, None };

        /// <summary>
        /// The transforms of a TBBO (trade with the venue's best bid and offer) record's ten words, measured on a bought day of QQQ on XNAS.ITCH, by word: 0 header: delta; 1 <c>ts_event</c>: delta;
        /// 2 <c>price</c>: zigzag; 3 size, action, side, flags, depth: none; 4 <c>ts_recv</c>: delta; 5 <c>ts_in_delta</c>, <c>sequence</c>: delta; 6 <c>bid_px_00</c>: zigzag;
        /// 7 <c>ask_px_00</c>: zigzag; 8 sizes: none; 9 counts: none
        /// </summary>
        internal static readonly DbnWordTransform[] TbboWordTransforms = { Delta, Delta, ZigzagDelta, None, Delta, Delta, ZigzagDelta, ZigzagDelta, None, None };

        /// <summary>
        /// The transforms of an imbalance record's fourteen words, measured on a bought day of QQQ on XNAS.ITCH, of 528 records only, by word: 0 header: delta; 1 <c>ts_event</c>: delta;
        /// 2 <c>ts_recv</c>: delta; 3 <c>ref_price</c>: zigzag; 4 <c>auction_time</c>: none; 5 <c>cont_book_clr_price</c>: zigzag; 6 <c>auct_interest_clr_price</c>: zigzag;
        /// 7-13 the other prices, the quantities and the codes: none
        /// </summary>
        internal static readonly DbnWordTransform[] ImbalanceWordTransforms = { Delta, Delta, Delta, ZigzagDelta, None, ZigzagDelta, ZigzagDelta, None, None, None, None, None, None, None };

        /// <summary>
        /// The transforms of a status record's five words, measured on a bought day of every XNAS.ITCH symbol, by word: 0 header: zigzag; 1 <c>ts_event</c>: none; 2 <c>ts_recv</c>: none;
        /// 3 <c>action</c>, <c>reason</c>, <c>trading_event</c>, <c>is_trading</c>, <c>is_quoting</c>: none; 4 <c>is_short_sell_restricted</c>: zigzag
        /// </summary>
        internal static readonly DbnWordTransform[] StatusWordTransforms = { ZigzagDelta, None, None, None, ZigzagDelta };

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
            [Schema.Mbo] = MboWordTransforms,
            [Schema.Mbp1] = Mbp1WordTransforms,
            [Schema.Mbp10] = Mbp10WordTransforms,
            [Schema.Ohlcv1Sec] = OhlcvWordTransforms,
            [Schema.Ohlcv1Min] = OhlcvWordTransforms,
            [Schema.Ohlcv1Hour] = OhlcvWordTransforms,
            [Schema.Ohlcv1Day] = OhlcvWordTransforms,
            [Schema.OhlcvEod] = OhlcvWordTransforms,
            [Schema.Statistics] = StatisticsWordTransforms,
            [Schema.Tbbo] = TbboWordTransforms,
            [Schema.Imbalance] = ImbalanceWordTransforms,
            [Schema.Status] = StatusWordTransforms,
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
        public static Task<ArchiveIndex> WriteAsync<TSource, TRecord>(
            Stream dbnPackStream,
            DayFileFormat<TSource, TRecord> dayFileFormat,
            ArchiveFileIdentity identity,
            DbnBlockOrder order,
            IAsyncEnumerable<ArchiveSymbolDay<TSource>> symbolDays,
            CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            ArgumentNullException.ThrowIfNull(symbolDays);
            return WriteAsync(
                dbnPackStream,
                dayFileFormat,
                identity,
                order,
                DbnBlock.CompressionLevel,
                GetBlockEncoding(dayFileFormat?.Schema),
                ToEncodedDaysAsync(symbolDays, cancellationToken),
                cancellationToken);
        }

        /// <summary>
        /// Writes a file of the symbol-days, each encoded from its records or copied as the blocks of another file; they must come in <paramref name="order"/>, the order their blocks are written in
        /// </summary>
        /// <typeparam name="TSource">Record interface</typeparam>
        /// <typeparam name="TRecord">Record type of the schema's day files</typeparam>
        /// <param name="dbnPackStream">Writable stream, positioned where the file starts; left open</param>
        /// <param name="dayFileFormat">The schema's day files</param>
        /// <param name="identity">What the file is; its format must be DbnPack</param>
        /// <param name="order">The order the symbol-days come in</param>
        /// <param name="compressionLevel">The zstd level the encoded days' blocks are written at; a copied day keeps its blocks as they are</param>
        /// <param name="encodingChoice">The encoding the encoded days' slice blocks are written in</param>
        /// <param name="symbolDays">The symbol-days, each in the file's month, in <paramref name="order"/>, none twice; a copied day's blocks as <see cref="IsAsWrittenNow"/> accepts them,
        /// of the slice length the schema gets</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The index of the file written</returns>
        /// <exception cref="ArgumentException">The identity is of another format, or a symbol-day comes out of order or twice</exception>
        /// <exception cref="ArgumentOutOfRangeException">The level is out of the range <see cref="DbnBlock"/> writes, or the choice is no <see cref="DbnBlockEncodingChoice"/></exception>
        /// <exception cref="InvalidDataException">A record holds a value DBN cannot hold</exception>
        public static async Task<ArchiveIndex> WriteAsync<TSource, TRecord>(
            Stream dbnPackStream,
            DayFileFormat<TSource, TRecord> dayFileFormat,
            ArchiveFileIdentity identity,
            DbnBlockOrder order,
            int compressionLevel,
            DbnBlockEncodingChoice encodingChoice,
            IAsyncEnumerable<DbnPackArchiveDay<TSource>> symbolDays,
            CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            ArgumentNullException.ThrowIfNull(dayFileFormat);
            ArgumentNullException.ThrowIfNull(identity);
            ArgumentOutOfRangeException.ThrowIfLessThan(compressionLevel, DbnBlock.MinCompressionLevel);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(compressionLevel, DbnBlock.MaxCompressionLevel);
            if(!Enum.IsDefined(encodingChoice))
            {
                throw new ArgumentOutOfRangeException(nameof(encodingChoice), encodingChoice, "No such encoding choice.");
            }

            if(identity.Format != ArchiveFormat.DbnPack)
            {
                throw new ArgumentException(Invariant($"A DbnPack file cannot be of format {identity.Format}."), nameof(identity));
            }

            List<ArchiveIndexEntry> entries = new();
            DbnPackSliceLength sliceLength = GetSliceLength(dayFileFormat.Schema);
            await DbnPackFile.WriteAsync(
                dbnPackStream,
                ToIdentityJson(identity),
                ToDbnPackOrder(order),
                sliceLength,
                EncodeDbnPackDaysAsync(dayFileFormat, identity, sliceLength, compressionLevel, encodingChoice, symbolDays, entries, cancellationToken),
                cancellationToken).ConfigureAwait(false);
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
        /// Gets how much of a day a schema's slice blocks hold: 15 minutes for the 1-second and order book schemas, whose days are large and often read in part, a whole day for the rest
        /// </summary>
        internal static DbnPackSliceLength GetSliceLength(string schema)
        {
            return schema == Schema.ConsolidatedBBO1Sec || schema == Schema.Bbo1Sec || schema == Schema.Ohlcv1Sec || schema == Schema.Mbo || schema == Schema.Mbp1 || schema == Schema.Mbp10
                ? DbnPackSliceLength.FifteenMinutes
                : DbnPackSliceLength.Day;
        }

        /// <summary>
        /// Gets whether DbnPack has a word-transform table for a schema, by Databento's name of it: every schema the archive holds, some of which the cached client does not offer
        /// </summary>
        internal static bool HasWordTransforms(string schema)
        {
            return schema != null && WordTransformsBySchema.ContainsKey(schema);
        }

        /// <summary>
        /// Gets the encoding a schema's slice blocks are written in when the compactor's options name none: plain zstd for statistics, whose symbol-days mostly hold a record or a few,
        /// smaller as they are than in encoding 2, and encoding 2 for the rest. A schema of a record or a few a day the cache comes to hold, such as definitions, belongs with statistics.
        /// Status, though a symbol-day holds a few records, stays in encoding 2: with its table, its measured days took 98.7 % of their size in plain zstd.
        /// </summary>
        internal static DbnBlockEncodingChoice GetBlockEncoding(string schema)
        {
            return schema == Schema.Statistics ? DbnBlockEncodingChoice.ZstdOnly : DbnBlockEncodingChoice.WordTransformShuffleZstd;
        }

        /// <summary>
        /// Gets the encoding a schema's slice blocks are written in: the schema's own in <paramref name="bySchema"/>, else <paramref name="forAll"/>, else <see cref="GetBlockEncoding"/>'s
        /// </summary>
        internal static DbnBlockEncodingChoice ResolveBlockEncoding(string schema, DbnBlockEncodingChoice? forAll, IReadOnlyDictionary<string, DbnBlockEncodingChoice> bySchema)
        {
            return bySchema != null && bySchema.TryGetValue(schema, out DbnBlockEncodingChoice ofSchema) ? ofSchema : forAll ?? GetBlockEncoding(schema);
        }

        /// <summary>
        /// Gets the transforms a schema's records are written with, measured on real data; none for a schema not in the table, whose blocks then take zigzag delta on every word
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
        /// Cuts a symbol-day's DBN into its header block and a block per slice that has records. A record goes into the slice its filter time falls in, or into the slice of the record before it when
        /// that one is later, so the slices stay in order and put one after another give back the exact DBN; a slice holding such a record says so.
        /// A record of no filter time stays with the record before.
        /// </summary>
        /// <exception cref="InvalidDataException">The DBN holds other records than those given</exception>
        internal static DbnPackDay SliceDay<TSource, TRecord>(
            DayFileFormat<TSource, TRecord> dayFileFormat,
            string symbol,
            DateTime date,
            IReadOnlyList<TRecord> records,
            byte[] dbnBytes,
            DbnPackSliceLength sliceLength,
            int compressionLevel = DbnBlock.CompressionLevel,
            DbnBlockEncodingChoice encodingChoice = DbnBlockEncodingChoice.WordTransformShuffleZstd)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            List<SliceRecordRange> recordRanges = GetSliceRecordRanges(dayFileFormat, date, records, sliceLength);
            int recordsOffset = DbnBlock.FindRecordsOffset(dbnBytes);
            byte[] headerBlock = DbnBlock.FromBytesAsTheyAre(dbnBytes.AsSpan(0, recordsOffset), compressionLevel);
            List<DbnPackSlice> slices = new();
            AddSliceBlocks(dayFileFormat, symbol, date, records.Count, dbnBytes, recordsOffset, recordRanges, slices, compressionLevel, encodingChoice);
            return new DbnPackDay(symbol, date.Day, headerBlock, slices);
        }

        /// <summary>
        /// Encodes a symbol-day's records into the blocks <see cref="SliceDay"/> cuts from the day's DBN, encoding the records of several whole slices at a time, of at most
        /// <paramref name="maxRecordsEncodedAtOnce"/> records unless one slice alone holds more, so a day past what one buffer holds is compacted too
        /// </summary>
        /// <exception cref="InvalidDataException">A record holds a value DBN cannot hold</exception>
        internal static async Task<DbnPackDay> EncodeDayAsync<TSource, TRecord>(
            DayFileFormat<TSource, TRecord> dayFileFormat,
            string dataset,
            string symbol,
            DateTime date,
            TRecord[] records,
            DbnPackSliceLength sliceLength,
            int compressionLevel,
            DbnBlockEncodingChoice encodingChoice,
            CancellationToken cancellationToken,
            int maxRecordsEncodedAtOnce = DayFile.MaxRecordsEncodedAtOnce)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            if(records.Length <= maxRecordsEncodedAtOnce)
            {
                byte[] dbnBytes = await DayFile.EncodeDbnAsync(dayFileFormat, dataset, symbol, date, records, cancellationToken).ConfigureAwait(false);
                return SliceDay(dayFileFormat, symbol, date, records, dbnBytes, sliceLength, compressionLevel, encodingChoice);
            }

            // the header names every instrument id of the day, so it is the whole day's; the header each part is encoded with is dropped
            DbnMetadata metadata = DayFile.CreateCheckedMetadata(dayFileFormat, dataset, symbol, date, records);
            byte[] headerBytes = await DayFile.EncodeDbnAsync(dayFileFormat, metadata, symbol, date, Array.Empty<TRecord>(), cancellationToken).ConfigureAwait(false);
            List<SliceRecordRange> recordRanges = GetSliceRecordRanges(dayFileFormat, date, records, sliceLength);
            List<DbnPackSlice> slices = new();
            for(int partFirstRange = 0; partFirstRange < recordRanges.Count;)
            {
                int partEndRange = partFirstRange;
                int partRecordCount = 0;
                while(partEndRange < recordRanges.Count && (partRecordCount == 0 || partRecordCount + recordRanges[partEndRange].RecordCount <= maxRecordsEncodedAtOnce))
                {
                    partRecordCount += recordRanges[partEndRange].RecordCount;
                    ++partEndRange;
                }

                ArraySegment<TRecord> partRecords = new(records, recordRanges[partFirstRange].FirstRecord, partRecordCount);
                byte[] partDbn = await DayFile.EncodeDbnAsync(dayFileFormat, metadata, symbol, date, partRecords, cancellationToken).ConfigureAwait(false);
                int recordsOffset = DbnBlock.FindRecordsOffset(partDbn);
                List<SliceRecordRange> partRanges = recordRanges.GetRange(partFirstRange, partEndRange - partFirstRange);
                AddSliceBlocks(dayFileFormat, symbol, date, partRecordCount, partDbn, recordsOffset, partRanges, slices, compressionLevel, encodingChoice);
                partFirstRange = partEndRange;
            }

            return new DbnPackDay(symbol, date.Day, DbnBlock.FromBytesAsTheyAre(headerBytes, compressionLevel), slices);
        }

        /// <summary>
        /// Gets the range of records each slice holds, one for each slice that has records. A record goes into the slice its filter time falls in, or into the slice of the record
        /// before it when that one is later, so the slices stay in order; a slice holding such a record says so. A record of no filter time stays with the record before.
        /// </summary>
        private static List<SliceRecordRange> GetSliceRecordRanges<TSource, TRecord>(
            DayFileFormat<TSource, TRecord> dayFileFormat,
            DateTime date,
            IReadOnlyList<TRecord> records,
            DbnPackSliceLength sliceLength)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            long sliceTicks = DbnPackSliceLengths.GetDuration(sliceLength).Ticks;
            int lastSlice = DbnPackSliceLengths.GetSliceCount(sliceLength) - 1;
            long dayStartTicks = date.Date.Ticks;
            List<SliceRecordRange> recordRanges = new();
            int rangeFirstRecord = 0;
            int currentSlice = -1;
            bool holdsEarlierRecords = false;
            for(int i = 0; i < records.Count; ++i)
            {
                DateTime? filterTime = dayFileFormat.GetFilterTime(records[i]);
                int naturalSlice = !filterTime.HasValue ? int.MinValue
                    : filterTime.Value.Ticks < dayStartTicks ? -1
                    : (int)Math.Min((filterTime.Value.Ticks - dayStartTicks) / sliceTicks, lastSlice);
                int slice = Math.Max(Math.Max(currentSlice, 0), naturalSlice);
                if(slice != currentSlice && i > rangeFirstRecord)
                {
                    recordRanges.Add(new SliceRecordRange(currentSlice, rangeFirstRecord, i - rangeFirstRecord, holdsEarlierRecords));
                    rangeFirstRecord = i;
                    holdsEarlierRecords = false;
                }

                currentSlice = slice;
                holdsEarlierRecords |= filterTime.HasValue && naturalSlice < slice;
            }

            if(records.Count > rangeFirstRecord)
            {
                recordRanges.Add(new SliceRecordRange(currentSlice, rangeFirstRecord, records.Count - rangeFirstRecord, holdsEarlierRecords));
            }

            return recordRanges;
        }

        /// <summary>
        /// Adds a block for each slice's records, cut from DBN holding exactly those records after its header
        /// </summary>
        /// <exception cref="InvalidDataException">The DBN holds other records than the ranges'</exception>
        private static void AddSliceBlocks<TSource, TRecord>(
            DayFileFormat<TSource, TRecord> dayFileFormat,
            string symbol,
            DateTime date,
            int expectedRecordCount,
            byte[] dbnBytes,
            int recordsOffset,
            IReadOnlyList<SliceRecordRange> recordRanges,
            List<DbnPackSlice> slices,
            int compressionLevel,
            DbnBlockEncodingChoice encodingChoice)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            DbnWordTransform[] wordTransforms = GetWordTransforms(dayFileFormat.Schema);
            int byteOffset = recordsOffset;
            foreach(SliceRecordRange range in recordRanges)
            {
                int rangeByteStart = byteOffset;
                for(int i = 0; i < range.RecordCount; ++i)
                {
                    int recordLength = byteOffset < dbnBytes.Length ? dbnBytes[byteOffset] * 4 : 0;
                    if(recordLength == 0 || recordLength > dbnBytes.Length - byteOffset)
                    {
                        throw new InvalidDataException(Invariant($"{symbol} {date:yyyy-MM-dd}'s DBN holds fewer records than its {expectedRecordCount}."));
                    }

                    byteOffset += recordLength;
                }

                byte[] sliceBlock = DbnBlock.FromRecords(dbnBytes.AsSpan(rangeByteStart, byteOffset - rangeByteStart), wordTransforms, compressionLevel, encodingChoice);
                slices.Add(new DbnPackSlice(range.SliceNumber, range.RecordCount, range.HoldsEarlierRecords, sliceBlock));
            }

            if(byteOffset != dbnBytes.Length)
            {
                throw new InvalidDataException(Invariant($"{symbol} {date:yyyy-MM-dd}'s DBN holds more records than its {expectedRecordCount}."));
            }
        }

        /// <summary>
        /// Gets whether a symbol-day's blocks are as compaction writes them today, so a new file can copy them as they are rather than encode the day again: its header block a DBN header alone,
        /// in plain zstd and of the DBN version day files are written in, and each slice in encoding 2 or plain zstd. The slice length and the transforms are the file's and each block's own;
        /// neither is looked at here. Only the header block is decoded.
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

        private static async IAsyncEnumerable<DbnPackDay> EncodeDbnPackDaysAsync<TSource, TRecord>(
            DayFileFormat<TSource, TRecord> dayFileFormat,
            ArchiveFileIdentity identity,
            DbnPackSliceLength sliceLength,
            int compressionLevel,
            DbnBlockEncodingChoice encodingChoice,
            IAsyncEnumerable<DbnPackArchiveDay<TSource>> symbolDays,
            List<ArchiveIndexEntry> entries,
            [EnumeratorCancellation] CancellationToken cancellationToken)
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
                        throw new ArgumentException(
                            Invariant($"{symbolDay.Symbol} {symbolDay.Date:yyyy-MM-dd}'s blocks are of {symbolDay.CopiedSliceLength} slices, the file's {sliceLength}."),
                            nameof(symbolDays));
                    }

                    entries.Add(new ArchiveIndexEntry(symbolDay.Symbol, symbolDay.Date.Day, symbolDay.RecordCount));
                    yield return symbolDay.CopiedBlocks;
                    continue;
                }

                // the day files' records are the DBN record type, read from day files or from an archive file
                TRecord[] records = symbolDay.Records.Cast<TRecord>().ToArray();
                DbnPackDay day = await EncodeDayAsync(dayFileFormat, identity.Dataset, symbolDay.Symbol, symbolDay.Date, records, sliceLength, compressionLevel, encodingChoice, cancellationToken)
                    .ConfigureAwait(false);
                entries.Add(new ArchiveIndexEntry(symbolDay.Symbol, symbolDay.Date.Day, records.Length));
                yield return day;
            }
        }

        private static async IAsyncEnumerable<DbnPackArchiveDay<TSource>> ToEncodedDaysAsync<TSource>(
            IAsyncEnumerable<ArchiveSymbolDay<TSource>> symbolDays,
            [EnumeratorCancellation] CancellationToken cancellationToken)
            where TSource : class, IRecord
        {
            await foreach(ArchiveSymbolDay<TSource> symbolDay in symbolDays.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                yield return DbnPackArchiveDay<TSource>.Encoded(symbolDay);
            }
        }

        /// <summary>
        /// The records of one slice: its number, where they start among the day's records and how many, and whether one belongs to an earlier slice
        /// </summary>
        private readonly record struct SliceRecordRange(int SliceNumber, int FirstRecord, int RecordCount, bool HoldsEarlierRecords);
    }
}
