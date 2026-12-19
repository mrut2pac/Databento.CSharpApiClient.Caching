using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Databento.CSharpApiClient.Caching.Archive.DbnPack
{
    /// <summary>
    /// Writes DbnPack files, archives of DBN: each symbol-day's DBN (one symbol's records of one UTC day) stored as blocks (see <see cref="DbnBlock"/>), one after another,
    /// then an index of where each sits and a fixed trailer that finds the index. A slice is a stretch of the day from 00:00 UTC, of the file's <see cref="DbnPackSliceLength"/>,
    /// whose records form a block of their own. A <c>DBNPK02</c> file keeps a day's DBN header in a block of its own and its records in a block per time slice that has records,
    /// so a read of part of a day decodes only its slices; a <c>DBNPK01</c> file keeps each day whole in one block.
    /// </summary>
    internal static class DbnPackFile
    {
        /// <summary>
        /// File name extension of a DbnPack file
        /// </summary>
        public const string Extension = ".dbnpack";

        /// <summary>
        /// Bytes of each magic
        /// </summary>
        public const int MagicLength = 7;

        /// <summary>
        /// Bytes the trailer takes at the end of the file: the index's offset and length, then the magic
        /// </summary>
        public const int TrailerLength = sizeof(long) + sizeof(int) + MagicLength;

        /// <summary>
        /// The slice number that marks a day's header block, past every real slice number; in a <c>DBNPK01</c> index the day's one block, header and records, takes it too
        /// </summary>
        public const byte HeaderSlice = 127;

        /// <summary>
        /// Bytes of one block's entry in a <c>DBNPK02</c> index: a u16 of the day in bits 0-4, the slice number in bits 5-11 and the earlier-records flag in bit 12, the rest zero;
        /// then the block length and the record count, u32 each
        /// </summary>
        public const int Entry02Length = sizeof(ushort) + sizeof(uint) + sizeof(uint);

        /// <summary>
        /// Written at the start and at the end of a version 1 file: one block per symbol-day
        /// </summary>
        internal static readonly byte[] Magic01 = "DBNPK01"u8.ToArray();

        /// <summary>
        /// Written at the start and at the end of a version 2 file: a header block and a block per slice per symbol-day
        /// </summary>
        internal static readonly byte[] Magic02 = "DBNPK02"u8.ToArray();

        /// <summary>
        /// Writes a <c>DBNPK02</c> file: each day's header block and slice blocks, then the index and the trailer
        /// </summary>
        /// <param name="dbnPackStream">Writable stream, positioned where the file starts; left open</param>
        /// <param name="metadata">What the file is, in the writer's words, kept in the index for its reader: the cache keeps the file's identity there,
        /// so a renamed or copied file still says what it holds</param>
        /// <param name="order">The order the symbol-days come in, which the index records so a reader finds each block</param>
        /// <param name="sliceLength">How much of a day each slice block holds</param>
        /// <param name="symbolDays">Each symbol-day's blocks, in <paramref name="order"/>, none twice</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The index written</returns>
        /// <exception cref="ArgumentException">A day comes out of order or twice, its day is not 1 to 31, or its slices are out of order, past the day's last slice, or empty</exception>
        public static async Task<DbnPackIndex> WriteAsync(
            Stream dbnPackStream,
            string metadata,
            DbnPackOrder order,
            DbnPackSliceLength sliceLength,
            IAsyncEnumerable<DbnPackDay> symbolDays,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(dbnPackStream);
            ArgumentNullException.ThrowIfNull(metadata);
            ArgumentNullException.ThrowIfNull(symbolDays);
            CheckOrder(order);
            if(!DbnPackSliceLengths.IsKnown(sliceLength))
            {
                throw new ArgumentOutOfRangeException(nameof(sliceLength), sliceLength, "No such slice length.");
            }

            int sliceCount = DbnPackSliceLengths.GetSliceCount(sliceLength);
            await dbnPackStream.WriteAsync(Magic02, cancellationToken).ConfigureAwait(false);
            long nextBlockOffset = Magic02.Length;
            List<DbnPackIndexDay> days = new();
            DbnPackDay previous = null;
            await foreach(DbnPackDay symbolDay in symbolDays.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                CheckNext(order, previous?.Symbol, previous?.Day ?? 0, symbolDay.Symbol, symbolDay.Day);
                previous = symbolDay;
                if(symbolDay.HeaderBlock.IsEmpty)
                {
                    throw new ArgumentException(Invariant($"{symbolDay.Symbol} day {symbolDay.Day} has no header block."), nameof(symbolDays));
                }

                List<DbnPackBlock> blocks = new() { new DbnPackBlock(HeaderSlice, false, symbolDay.HeaderBlock.Length, 0) };
                await dbnPackStream.WriteAsync(symbolDay.HeaderBlock, cancellationToken).ConfigureAwait(false);
                int previousSlice = -1;
                foreach(DbnPackSlice slice in symbolDay.Slices)
                {
                    if(slice.SliceNumber <= previousSlice || slice.SliceNumber >= sliceCount || slice.RecordCount < 1 || slice.Block.IsEmpty)
                    {
                        throw new ArgumentException(
                            Invariant($"{symbolDay.Symbol} day {symbolDay.Day} has slice {slice.SliceNumber} of {slice.RecordCount} records after slice {previousSlice}, ")
                                + Invariant($"of {sliceCount} slices a day."),
                            nameof(symbolDays));
                    }

                    previousSlice = slice.SliceNumber;
                    await dbnPackStream.WriteAsync(slice.Block, cancellationToken).ConfigureAwait(false);
                    blocks.Add(new DbnPackBlock((byte)slice.SliceNumber, slice.HoldsEarlierRecords, slice.Block.Length, slice.RecordCount));
                }

                days.Add(new DbnPackIndexDay(symbolDay.Symbol, (byte)symbolDay.Day, nextBlockOffset, blocks.ToArray()));
                nextBlockOffset += blocks.Sum(block => (long)block.BlockLength);
            }

            DbnPackIndex index = new(2, metadata, order, sliceLength, days);
            await WriteIndexAndTrailerAsync(dbnPackStream, index, nextBlockOffset, Magic02, cancellationToken).ConfigureAwait(false);
            return index;
        }

        /// <summary>
        /// Writes a <c>DBNPK01</c> file, as releases before <c>DBNPK02</c> did: each symbol-day's whole DBN as one block, then the index and the trailer. The cache writes <c>DBNPK02</c>;
        /// this stays so that tests can make files of the older version for it to read.
        /// </summary>
        /// <param name="dbnPackStream">Writable stream, positioned where the file starts; left open</param>
        /// <param name="metadata">What the file is, in the writer's words</param>
        /// <param name="order">The order the blocks come in</param>
        /// <param name="symbolDays">Each symbol-day's block, of encoding 0 or 1, in <paramref name="order"/>, none twice</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The index written</returns>
        /// <exception cref="ArgumentException">A block comes out of order or twice, or its day is not 1 to 31</exception>
        public static async Task<DbnPackIndex> WriteDbnPack01Async(
            Stream dbnPackStream,
            string metadata,
            DbnPackOrder order,
            IAsyncEnumerable<DbnPack01Day> symbolDays,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(dbnPackStream);
            ArgumentNullException.ThrowIfNull(metadata);
            ArgumentNullException.ThrowIfNull(symbolDays);
            CheckOrder(order);

            await dbnPackStream.WriteAsync(Magic01, cancellationToken).ConfigureAwait(false);
            long nextBlockOffset = Magic01.Length;
            List<DbnPackIndexDay> days = new();
            DbnPack01Day previous = null;
            await foreach(DbnPack01Day symbolDay in symbolDays.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                CheckNext(order, previous?.Symbol, previous?.Day ?? 0, symbolDay.Symbol, symbolDay.Day);
                previous = symbolDay;
                await dbnPackStream.WriteAsync(symbolDay.Block, cancellationToken).ConfigureAwait(false);
                days.Add(new DbnPackIndexDay(symbolDay.Symbol, (byte)symbolDay.Day, nextBlockOffset, new[] { new DbnPackBlock(HeaderSlice, false, symbolDay.Block.Length, symbolDay.RecordCount) }));
                nextBlockOffset += symbolDay.Block.Length;
            }

            DbnPackIndex index = new(1, metadata, order, DbnPackSliceLength.Day, days);
            await WriteIndexAndTrailerAsync(dbnPackStream, index, nextBlockOffset, Magic01, cancellationToken).ConfigureAwait(false);
            return index;
        }

        private static void CheckOrder(DbnPackOrder order)
        {
            if(!DbnPackOrders.IsKnown(order))
            {
                throw new ArgumentOutOfRangeException(nameof(order), order, "No such order.");
            }
        }

        /// <summary>
        /// Checks a symbol-day as written, so a file never claims an order it does not have, and a symbol-day comes once
        /// </summary>
        /// <exception cref="ArgumentException">The day is not 1 to 31, or does not come after the previous day in the order</exception>
        private static void CheckNext(DbnPackOrder order, string previousSymbol, int previousDay, string symbol, int day)
        {
            if(day < 1 || day > 31)
            {
                throw new ArgumentException(Invariant($"{symbol} day {day} is not a day of a month."));
            }

            if(previousSymbol != null && DbnPackOrders.Compare(order, previousSymbol, previousDay, symbol, day) >= 0)
            {
                throw new ArgumentException(Invariant($"{symbol} day {day} comes after {previousSymbol} day {previousDay}, out of {order} order."));
            }
        }

        /// <summary>
        /// Writes a file's index, then its trailer, which finds the index and ends with the magic
        /// </summary>
        /// <param name="dbnPackStream">Writable stream, positioned where the blocks end</param>
        /// <param name="index">The index</param>
        /// <param name="indexOffset">Where the index starts in the file</param>
        /// <param name="magic">The file's magic</param>
        /// <param name="cancellationToken">Cancellation token</param>
        internal static async Task WriteIndexAndTrailerAsync(Stream dbnPackStream, DbnPackIndex index, long indexOffset, byte[] magic, CancellationToken cancellationToken)
        {
            byte[] indexBytes = index.Encode();
            await dbnPackStream.WriteAsync(indexBytes, cancellationToken).ConfigureAwait(false);

            byte[] trailer = new byte[TrailerLength];
            BinaryPrimitives.WriteInt64LittleEndian(trailer, indexOffset);
            BinaryPrimitives.WriteInt32LittleEndian(trailer.AsSpan(sizeof(long)), indexBytes.Length);
            magic.CopyTo(trailer, sizeof(long) + sizeof(int));
            await dbnPackStream.WriteAsync(trailer, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// One symbol-day to write into a <c>DBNPK02</c> file
    /// </summary>
    /// <param name="Symbol">Raw symbol</param>
    /// <param name="Day">Day of the month, 1 to 31</param>
    /// <param name="HeaderBlock">The day's DBN header, as a block of encoding 0</param>
    /// <param name="Slices">The day's slices that have records, in slice order</param>
    internal sealed record DbnPackDay(string Symbol, int Day, ReadOnlyMemory<byte> HeaderBlock, IReadOnlyList<DbnPackSlice> Slices);

    /// <summary>
    /// One time slice of a symbol-day, with records
    /// </summary>
    /// <param name="SliceNumber">Slice number, from 0 at 00:00 UTC</param>
    /// <param name="RecordCount">Records the slice holds, at least one</param>
    /// <param name="HoldsEarlierRecords">Whether the slice holds a record whose filter time belongs to an earlier slice. A record never goes into an earlier slice than the record before it,
    /// so one that comes after a later record stays in that record's slice; a read of a range that ends before this slice still reads it, so as not to miss the record.</param>
    /// <param name="Block">The slice's records, as <see cref="DbnBlock.FromRecords"/> encodes them</param>
    internal sealed record DbnPackSlice(int SliceNumber, int RecordCount, bool HoldsEarlierRecords, ReadOnlyMemory<byte> Block);

    /// <summary>
    /// One symbol-day to write into a <c>DBNPK01</c> file
    /// </summary>
    /// <param name="Symbol">Raw symbol</param>
    /// <param name="Day">Day of the month, 1 to 31</param>
    /// <param name="RecordCount">Records the day holds</param>
    /// <param name="Block">The symbol-day's whole DBN, as <see cref="DbnBlock.FromDbn"/> encodes it</param>
    internal sealed record DbnPack01Day(string Symbol, int Day, int RecordCount, ReadOnlyMemory<byte> Block);

    /// <summary>
    /// One block of a symbol-day in a DbnPack file: its header block, which in a <c>DBNPK01</c> file holds the whole day, or a slice
    /// </summary>
    /// <param name="SliceNumber">Slice number, or <see cref="DbnPackFile.HeaderSlice"/> for the header block</param>
    /// <param name="HoldsEarlierRecords">Whether the slice holds a record whose time falls in an earlier slice</param>
    /// <param name="BlockLength">Bytes of the block</param>
    /// <param name="RecordCount">Records the block holds</param>
    internal readonly record struct DbnPackBlock(byte SliceNumber, bool HoldsEarlierRecords, int BlockLength, int RecordCount);

    /// <summary>
    /// Where one symbol-day's blocks sit in a DbnPack file: one after another, its header block first
    /// </summary>
    /// <param name="Day">Day of the month</param>
    /// <param name="BlockOffset">Offset of the day's first block in the file</param>
    /// <param name="DayBlocksLength">Bytes of all the day's blocks together, its header block's and its slices'</param>
    /// <param name="RecordCount">Records the day holds</param>
    /// <param name="FirstBlockIndex">Index of the day's header block among the index's blocks</param>
    /// <param name="BlockCount">How many blocks the day has, its header block counted</param>
    internal readonly record struct DbnPackEntry(byte Day, long BlockOffset, long DayBlocksLength, int RecordCount, int FirstBlockIndex, int BlockCount);

    /// <summary>
    /// A symbol-day of a DbnPack file, as its index lists it: the symbol, and where the day's blocks sit
    /// </summary>
    /// <param name="Symbol">The symbol</param>
    /// <param name="Entry">The day and where its blocks sit</param>
    internal readonly record struct DbnPackSymbolEntry(string Symbol, DbnPackEntry Entry);

    /// <summary>
    /// One symbol-day's blocks, from which an index is built
    /// </summary>
    /// <param name="Symbol">Raw symbol</param>
    /// <param name="Day">Day of the month</param>
    /// <param name="BlockOffset">Offset of the day's first block in the file</param>
    /// <param name="Blocks">The day's blocks, its header block first</param>
    internal sealed record DbnPackIndexDay(string Symbol, byte Day, long BlockOffset, DbnPackBlock[] Blocks);

    /// <summary>
    /// The index of a DbnPack file: its symbols sorted, for each its days with where their blocks sit, in arrays, so an open file keeps about 40 bytes per symbol-day,
    /// 12 per block and a string per symbol
    /// </summary>
    internal sealed class DbnPackIndex
    {
        private readonly string[] symbols;

        /// <summary>
        /// Index in <see cref="entries"/> of each symbol's first day, and one past the last symbol's last
        /// </summary>
        private readonly int[] firstEntries;

        private readonly DbnPackEntry[] entries;

        private readonly DbnPackBlock[] blocks;

        /// <exception cref="ArgumentException">A symbol-day is listed twice, or holds more records than a day can</exception>
        public DbnPackIndex(int formatVersion, string metadata, DbnPackOrder order, DbnPackSliceLength sliceLength, IEnumerable<DbnPackIndexDay> days)
        {
            this.FormatVersion = formatVersion;
            this.Metadata = metadata;
            this.Order = order;
            this.SliceLength = sliceLength;
            DbnPackIndexDay[] sorted = days.OrderBy(day => day.Symbol, StringComparer.Ordinal).ThenBy(day => day.Day).ToArray();
            List<string> symbolList = new();
            List<int> firstEntryIndexes = new();
            List<DbnPackBlock> blockList = new();
            this.entries = new DbnPackEntry[sorted.Length];
            for(int i = 0; i < sorted.Length; ++i)
            {
                if(i > 0 && string.Equals(sorted[i].Symbol, sorted[i - 1].Symbol, StringComparison.Ordinal))
                {
                    if(sorted[i].Day == sorted[i - 1].Day)
                    {
                        throw new ArgumentException(Invariant($"{sorted[i].Symbol} day {sorted[i].Day} is listed twice."), nameof(days));
                    }
                }
                else
                {
                    symbolList.Add(sorted[i].Symbol);
                    firstEntryIndexes.Add(i);
                }

                long dayLength = sorted[i].Blocks.Sum(block => (long)block.BlockLength);
                long recordCount = sorted[i].Blocks.Sum(block => (long)block.RecordCount);
                if(recordCount > int.MaxValue)
                {
                    throw new ArgumentException(Invariant($"{sorted[i].Symbol} day {sorted[i].Day} holds {recordCount} records, more than a day can."), nameof(days));
                }

                this.entries[i] = new DbnPackEntry(sorted[i].Day, sorted[i].BlockOffset, dayLength, (int)recordCount, blockList.Count, sorted[i].Blocks.Length);
                blockList.AddRange(sorted[i].Blocks);
            }

            firstEntryIndexes.Add(sorted.Length);
            this.symbols = symbolList.ToArray();
            this.firstEntries = firstEntryIndexes.ToArray();
            this.blocks = blockList.ToArray();
        }

        /// <summary>
        /// Gets the file's version, the two digits of its magic: 1 for a block per day, 2 for a header block and slice blocks per day.
        /// </summary>
        public int FormatVersion { get; }

        /// <summary>
        /// Gets what the file is, as its writer put it.
        /// </summary>
        public string Metadata { get; }

        /// <summary>
        /// Gets the order the file holds its symbol-days in.
        /// </summary>
        public DbnPackOrder Order { get; }

        /// <summary>
        /// Gets how much of a day each slice block holds: a day for a <c>DBNPK01</c> file.
        /// </summary>
        public DbnPackSliceLength SliceLength { get; }

        /// <summary>
        /// Gets how many symbol-days the file holds.
        /// </summary>
        public int SymbolDayCount => this.entries.Length;

        /// <summary>
        /// Gets about how many bytes of heap the index keeps.
        /// </summary>
        public long EstimatedMemoryBytes => (2L * this.Metadata.Length)
            + (this.entries.Length * 40L)
            + (this.blocks.Length * 12L)
            + this.symbols.Sum(symbol => 24L + (2L * symbol.Length))
            + (this.firstEntries.Length * 4L);

        /// <summary>
        /// Reads an index from its encoded form, working out a <c>DBNPK02</c> file's block offsets from its block order
        /// </summary>
        /// <param name="indexBytes">The index</param>
        /// <param name="formatVersion">The file's version, from its magic</param>
        /// <param name="indexOffset">Where the index starts, which a <c>DBNPK02</c> file's blocks end at</param>
        /// <exception cref="InvalidDataException">The bytes are no index of the version</exception>
        public static DbnPackIndex Decode(ReadOnlySpan<byte> indexBytes, int formatVersion, long indexOffset)
        {
            try
            {
                int at = 0;
                int metadataLength = ReadInt32(indexBytes, ref at);
                string metadata = Encoding.UTF8.GetString(indexBytes.Slice(at, metadataLength));
                at += metadataLength;
                DbnPackOrder order = (DbnPackOrder)indexBytes[at];
                at += 1;
                if(!DbnPackOrders.IsKnown(order))
                {
                    throw new InvalidDataException(Invariant($"The archive file's symbol-days are in order {(byte)order}, which this build does not know."));
                }

                DbnPackSliceLength sliceLength = DbnPackSliceLength.Day;
                if(formatVersion >= 2)
                {
                    sliceLength = (DbnPackSliceLength)indexBytes[at];
                    at += 1;
                    if(!DbnPackSliceLengths.IsKnown(sliceLength))
                    {
                        throw new InvalidDataException(Invariant($"The archive file's slices are of length {(byte)sliceLength}, which this build does not know."));
                    }
                }

                List<DbnPackIndexDay> days = formatVersion >= 2 ? DecodeDays02(indexBytes, ref at, sliceLength) : DecodeDays01(indexBytes, ref at);
                if(at != indexBytes.Length)
                {
                    throw new InvalidDataException(Invariant($"The index ends at byte {at} of {indexBytes.Length}."));
                }

                if(formatVersion >= 2)
                {
                    days = PlaceBlocks(days, order, indexOffset);
                }

                return new DbnPackIndex(formatVersion, metadata, order, sliceLength, days);
            }
            catch(Exception ex) when(ex is ArgumentException || ex is IndexOutOfRangeException)
            {
                throw new InvalidDataException(Invariant($"The archive file's index cannot be read: {ex.Message}"), ex);
            }
        }

        /// <summary>
        /// Lists every symbol-day with where it sits, in the order the blocks are in the file
        /// </summary>
        public IEnumerable<DbnPackSymbolEntry> ListByOffset()
        {
            return Enumerable.Range(0, this.symbols.Length)
                .SelectMany(s => Enumerable.Range(this.firstEntries[s], this.firstEntries[s + 1] - this.firstEntries[s]).Select(i => new DbnPackSymbolEntry(this.symbols[s], this.entries[i])))
                .OrderBy(entry => entry.Entry.BlockOffset);
        }

        /// <summary>
        /// Finds where a symbol-day's blocks sit
        /// </summary>
        /// <returns><c>true</c> when the file holds the day</returns>
        public bool TryLocate(string symbol, int day, out DbnPackEntry entry)
        {
            int symbolIndex = Array.BinarySearch(this.symbols, symbol, StringComparer.Ordinal);
            if(symbolIndex >= 0)
            {
                for(int i = this.firstEntries[symbolIndex]; i < this.firstEntries[symbolIndex + 1]; ++i)
                {
                    if(this.entries[i].Day == day)
                    {
                        entry = this.entries[i];
                        return true;
                    }
                }
            }

            entry = default;
            return false;
        }

        /// <summary>
        /// Gets a symbol-day's blocks, its header block first, then its slices in order
        /// </summary>
        public ReadOnlySpan<DbnPackBlock> GetBlocks(DbnPackEntry entry)
        {
            return this.blocks.AsSpan(entry.FirstBlockIndex, entry.BlockCount);
        }

        /// <summary>
        /// Encodes the index in the layout of the file's version: the metadata and order, a <c>DBNPK02</c> file's slice length, then each symbol with its days, in order
        /// </summary>
        /// <exception cref="ArgumentException">A symbol is longer than an index holds</exception>
        public byte[] Encode()
        {
            using MemoryStream indexStream = new();
            using BinaryWriter writer = new(indexStream, Encoding.UTF8);
            byte[] metadataBytes = Encoding.UTF8.GetBytes(this.Metadata);
            writer.Write(metadataBytes.Length);
            writer.Write(metadataBytes);
            writer.Write((byte)this.Order);
            if(this.FormatVersion >= 2)
            {
                writer.Write((byte)this.SliceLength);
            }

            writer.Write(this.symbols.Length);
            for(int s = 0; s < this.symbols.Length; ++s)
            {
                WriteString(writer, this.symbols[s]);
                int firstEntry = this.firstEntries[s];
                int dayCount = this.firstEntries[s + 1] - firstEntry;
                if(this.FormatVersion >= 2)
                {
                    int blockCount = 0;
                    for(int i = firstEntry; i < firstEntry + dayCount; ++i)
                    {
                        blockCount += this.entries[i].BlockCount;
                    }

                    writer.Write(blockCount);
                    for(int i = firstEntry; i < firstEntry + dayCount; ++i)
                    {
                        foreach(DbnPackBlock block in this.GetBlocks(this.entries[i]))
                        {
                            writer.Write((ushort)(this.entries[i].Day | (block.SliceNumber << 5) | (block.HoldsEarlierRecords ? 1 << 12 : 0)));
                            writer.Write((uint)block.BlockLength);
                            writer.Write((uint)block.RecordCount);
                        }
                    }
                }
                else
                {
                    writer.Write(dayCount);
                    for(int i = firstEntry; i < firstEntry + dayCount; ++i)
                    {
                        writer.Write(this.entries[i].Day);
                        writer.Write(this.entries[i].BlockOffset);
                        writer.Write((int)this.entries[i].DayBlocksLength);
                        writer.Write(this.entries[i].RecordCount);
                    }
                }
            }

            writer.Flush();
            return indexStream.ToArray();
        }

        private static List<DbnPackIndexDay> DecodeDays01(ReadOnlySpan<byte> indexBytes, ref int at)
        {
            int symbolCount = ReadInt32(indexBytes, ref at);
            List<DbnPackIndexDay> days = new();
            for(int s = 0; s < symbolCount; ++s)
            {
                string symbol = ReadString(indexBytes, ref at);
                int dayCount = ReadInt32(indexBytes, ref at);
                for(int d = 0; d < dayCount; ++d)
                {
                    byte day = indexBytes[at];
                    at += 1;
                    long blockOffset = BinaryPrimitives.ReadInt64LittleEndian(indexBytes[at..]);
                    at += sizeof(long);
                    int blockLength = ReadInt32(indexBytes, ref at);
                    int recordCount = ReadInt32(indexBytes, ref at);
                    days.Add(new DbnPackIndexDay(symbol, day, blockOffset, new[] { new DbnPackBlock(DbnPackFile.HeaderSlice, false, blockLength, recordCount) }));
                }
            }

            return days;
        }

        /// <summary>
        /// Reads a <c>DBNPK02</c> index's symbols and their blocks: each day a header block of no records, then its slices in order, none empty, days in order
        /// </summary>
        /// <exception cref="InvalidDataException">An entry is out of place or holds a value no entry has</exception>
        private static List<DbnPackIndexDay> DecodeDays02(ReadOnlySpan<byte> indexBytes, ref int at, DbnPackSliceLength sliceLength)
        {
            int sliceCount = DbnPackSliceLengths.GetSliceCount(sliceLength);
            int symbolCount = ReadInt32(indexBytes, ref at);
            List<DbnPackIndexDay> days = new();
            for(int s = 0; s < symbolCount; ++s)
            {
                string symbol = ReadString(indexBytes, ref at);
                int blockCount = ReadInt32(indexBytes, ref at);
                if(blockCount < 0 || (long)blockCount * DbnPackFile.Entry02Length > indexBytes.Length - at)
                {
                    throw new InvalidDataException(Invariant($"{symbol} lists {blockCount} blocks, more than the index holds."));
                }

                List<DbnPackBlock> dayBlocks = null;
                byte day = 0;
                for(int b = 0; b < blockCount; ++b)
                {
                    ushort daySlice = BinaryPrimitives.ReadUInt16LittleEndian(indexBytes[at..]);
                    uint blockLength = BinaryPrimitives.ReadUInt32LittleEndian(indexBytes[(at + sizeof(ushort))..]);
                    uint recordCount = BinaryPrimitives.ReadUInt32LittleEndian(indexBytes[(at + sizeof(ushort) + sizeof(uint))..]);
                    at += DbnPackFile.Entry02Length;
                    byte blockDay = (byte)(daySlice & 31);
                    byte slice = (byte)((daySlice >> 5) & 127);
                    bool holdsEarlierRecords = ((daySlice >> 12) & 1) != 0;
                    if(daySlice >> 13 != 0 || blockDay < 1 || blockLength < 1 || blockLength > int.MaxValue || recordCount > int.MaxValue)
                    {
                        throw new InvalidDataException(Invariant($"{DescribeEntry(symbol, b, blockDay, slice)} has entry {daySlice:x4}, {blockLength} bytes and {recordCount} records."));
                    }

                    if(slice == DbnPackFile.HeaderSlice)
                    {
                        if(holdsEarlierRecords || recordCount != 0 || (dayBlocks != null && blockDay <= day))
                        {
                            throw new InvalidDataException(Invariant($"{DescribeEntry(symbol, b, blockDay, slice)} is a header block of {recordCount} records out of place."));
                        }

                        if(dayBlocks != null)
                        {
                            days.Add(new DbnPackIndexDay(symbol, day, 0, dayBlocks.ToArray()));
                        }

                        day = blockDay;
                        dayBlocks = new List<DbnPackBlock>();
                    }
                    else if(dayBlocks == null || blockDay != day || slice >= sliceCount || recordCount < 1 || (dayBlocks.Count > 1 && slice <= dayBlocks[^1].SliceNumber))
                    {
                        throw new InvalidDataException(Invariant($"{DescribeEntry(symbol, b, blockDay, slice)} of {recordCount} records is out of place, of {sliceCount} slices a day."));
                    }

                    dayBlocks.Add(new DbnPackBlock(slice, holdsEarlierRecords, (int)blockLength, (int)recordCount));
                }

                if(dayBlocks != null)
                {
                    days.Add(new DbnPackIndexDay(symbol, day, 0, dayBlocks.ToArray()));
                }
            }

            return days;
        }

        /// <summary>
        /// Names an index entry in the message of the exception that refuses it
        /// </summary>
        private static string DescribeEntry(string symbol, int blockIndex, int day, int sliceNumber)
        {
            return Invariant($"{symbol} block {blockIndex} (day {day}, slice {sliceNumber})");
        }

        /// <summary>
        /// Works out where each day's blocks sit: one after another in the file's block order, from the magic up to the index
        /// </summary>
        /// <exception cref="InvalidDataException">The blocks do not fill the file from the magic up to the index</exception>
        private static List<DbnPackIndexDay> PlaceBlocks(List<DbnPackIndexDay> days, DbnPackOrder order, long indexOffset)
        {
            DbnPackIndexDay[] inFileOrder = days.ToArray();
            Array.Sort(inFileOrder, (a, b) => DbnPackOrders.Compare(order, a.Symbol, a.Day, b.Symbol, b.Day));
            List<DbnPackIndexDay> placed = new(inFileOrder.Length);
            long nextBlockOffset = DbnPackFile.MagicLength;
            foreach(DbnPackIndexDay day in inFileOrder)
            {
                placed.Add(day with { BlockOffset = nextBlockOffset });
                nextBlockOffset += day.Blocks.Sum(block => (long)block.BlockLength);
            }

            if(nextBlockOffset != indexOffset)
            {
                throw new InvalidDataException(Invariant($"The archive file's blocks end at {nextBlockOffset}, its index starts at {indexOffset}."));
            }

            return placed;
        }

        private static void WriteString(BinaryWriter writer, string text)
        {
            byte[] utf8Bytes = Encoding.UTF8.GetBytes(text);
            if(utf8Bytes.Length > ushort.MaxValue)
            {
                throw new ArgumentException(Invariant($"A symbol of {utf8Bytes.Length} UTF-8 bytes is longer than an index holds."), nameof(text));
            }

            writer.Write((ushort)utf8Bytes.Length);
            writer.Write(utf8Bytes);
        }

        private static string ReadString(ReadOnlySpan<byte> indexBytes, ref int at)
        {
            int utf8Length = BinaryPrimitives.ReadUInt16LittleEndian(indexBytes[at..]);
            at += sizeof(ushort);
            string text = Encoding.UTF8.GetString(indexBytes.Slice(at, utf8Length));
            at += utf8Length;
            return text;
        }

        private static int ReadInt32(ReadOnlySpan<byte> indexBytes, ref int at)
        {
            int value = BinaryPrimitives.ReadInt32LittleEndian(indexBytes[at..]);
            at += sizeof(int);
            return value;
        }
    }
}
