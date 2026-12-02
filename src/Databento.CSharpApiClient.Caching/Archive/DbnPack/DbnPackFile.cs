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
    /// Writes archive files of the DBN format: each symbol-day's DBN stored as one block (see <see cref="DbnBlock"/>), one after another,
    /// then an index of where each sits and a fixed trailer that finds the index. A read is one index lookup, one positional read and one
    /// decode, so reads need no lock and decode only the day asked for.
    /// </summary>
    internal static class DbnPackFile
    {
        /// <summary>
        /// File name extension of a DbnPack file
        /// </summary>
        public const string Extension = ".dbnpack";

        /// <summary>
        /// Bytes the trailer takes at the end of the file: the index's offset and length, then <see cref="Magic"/>
        /// </summary>
        public const int TrailerLength = sizeof(long) + sizeof(int) + MagicLength;

        /// <summary>
        /// Bytes of <see cref="Magic"/>
        /// </summary>
        private const int MagicLength = 7;

        /// <summary>
        /// Opens and closes the file, naming the format and its version, two digits of it
        /// </summary>
        internal static readonly byte[] Magic = "DBNPK01"u8.ToArray();

        /// <summary>
        /// Writes the blocks into a stream, then the index and the trailer
        /// </summary>
        /// <param name="dbnPackStream">Writable stream, positioned where the file starts; left open</param>
        /// <param name="metadata">What the file is, in the writer's words, kept in the index for its reader: the cache keeps the file's
        /// identity there, so a renamed or copied file still says what it holds</param>
        /// <param name="order">The order the blocks come in, which the index records so a rebuild can merge new days into them</param>
        /// <param name="symbolDays">Each symbol-day's block, in <paramref name="order"/>, none twice</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The index written</returns>
        /// <exception cref="ArgumentException">A block comes out of order or twice, or its day is not 1 to 31</exception>
        public static async Task<DbnPackIndex> WriteAsync(Stream dbnPackStream, string metadata, DbnPackOrder order, IAsyncEnumerable<DbnPackDay> symbolDays, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(dbnPackStream);
            ArgumentNullException.ThrowIfNull(metadata);
            ArgumentNullException.ThrowIfNull(symbolDays);
            if(!DbnPackOrders.IsKnown(order))
            {
                throw new ArgumentOutOfRangeException(nameof(order), order, "No such order.");
            }

            await dbnPackStream.WriteAsync(Magic, cancellationToken).ConfigureAwait(false);
            long nextBlockOffset = Magic.Length;
            List<(string Symbol, DbnPackEntry Entry)> entries = new();
            DbnPackDay previous = null;
            await foreach(DbnPackDay symbolDay in symbolDays.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                if(symbolDay.Day < 1 || symbolDay.Day > 31)
                {
                    throw new ArgumentException(Invariant($"{symbolDay.Symbol} day {symbolDay.Day} is not a day of a month."), nameof(symbolDays));
                }

                // checked as written, so a file never claims an order it does not have, and a symbol-day comes once
                if(previous != null && DbnPackOrders.Compare(order, previous.Symbol, previous.Day, symbolDay.Symbol, symbolDay.Day) >= 0)
                {
                    throw new ArgumentException(Invariant($"{symbolDay.Symbol} day {symbolDay.Day} comes after {previous.Symbol} day {previous.Day}, out of {order} order."), nameof(symbolDays));
                }

                previous = symbolDay;
                await dbnPackStream.WriteAsync(symbolDay.Block, cancellationToken).ConfigureAwait(false);
                entries.Add((symbolDay.Symbol, new DbnPackEntry((byte)symbolDay.Day, nextBlockOffset, symbolDay.Block.Length, symbolDay.RecordCount)));
                nextBlockOffset += symbolDay.Block.Length;
            }

            DbnPackIndex index = new(metadata, order, entries);
            byte[] indexBytes = index.Encode();
            await dbnPackStream.WriteAsync(indexBytes, cancellationToken).ConfigureAwait(false);

            byte[] trailer = new byte[TrailerLength];
            BinaryPrimitives.WriteInt64LittleEndian(trailer, nextBlockOffset);
            BinaryPrimitives.WriteInt32LittleEndian(trailer.AsSpan(sizeof(long)), indexBytes.Length);
            Magic.CopyTo(trailer, sizeof(long) + sizeof(int));
            await dbnPackStream.WriteAsync(trailer, cancellationToken).ConfigureAwait(false);
            return index;
        }
    }

    /// <summary>
    /// One symbol-day to write into a DbnPack file
    /// </summary>
    /// <param name="Symbol">Raw symbol</param>
    /// <param name="Day">Day of the month, 1 to 31</param>
    /// <param name="RecordCount">Records the day file holds</param>
    /// <param name="Block">The symbol-day's block, as <see cref="DbnBlock"/> encodes it</param>
    internal sealed record DbnPackDay(string Symbol, int Day, int RecordCount, ReadOnlyMemory<byte> Block);

    /// <summary>
    /// Where one symbol-day's block sits in a DbnPack file
    /// </summary>
    /// <param name="Day">Day of the month</param>
    /// <param name="BlockOffset">Offset of the block in the archive file</param>
    /// <param name="BlockLength">Bytes of the block</param>
    /// <param name="RecordCount">Records it holds</param>
    internal readonly record struct DbnPackEntry(byte Day, long BlockOffset, int BlockLength, int RecordCount);

    /// <summary>
    /// The index of a DbnPack file: its symbols sorted, and for each its days with where their blocks sit, in arrays, so an open
    /// file keeps about 24 bytes per symbol-day and a string per symbol
    /// </summary>
    internal sealed class DbnPackIndex
    {
        private readonly string[] symbols;

        /// <summary>
        /// Index in <see cref="entries"/> of each symbol's first day, and one past the last symbol's last
        /// </summary>
        private readonly int[] firstEntries;

        private readonly DbnPackEntry[] entries;

        /// <exception cref="ArgumentException">A symbol-day is listed twice</exception>
        public DbnPackIndex(string metadata, DbnPackOrder order, IEnumerable<(string Symbol, DbnPackEntry Entry)> entries)
        {
            this.Metadata = metadata;
            this.Order = order;
            (string Symbol, DbnPackEntry Entry)[] sorted = entries.OrderBy(entry => entry.Symbol, StringComparer.Ordinal).ThenBy(entry => entry.Entry.Day).ToArray();
            List<string> symbolList = new();
            List<int> firstEntryIndexes = new();
            for(int i = 0; i < sorted.Length; ++i)
            {
                if(i > 0 && string.Equals(sorted[i].Symbol, sorted[i - 1].Symbol, StringComparison.Ordinal))
                {
                    if(sorted[i].Entry.Day == sorted[i - 1].Entry.Day)
                    {
                        throw new ArgumentException(Invariant($"{sorted[i].Symbol} day {sorted[i].Entry.Day} is listed twice."), nameof(entries));
                    }

                    continue;
                }

                symbolList.Add(sorted[i].Symbol);
                firstEntryIndexes.Add(i);
            }

            firstEntryIndexes.Add(sorted.Length);
            this.symbols = symbolList.ToArray();
            this.firstEntries = firstEntryIndexes.ToArray();
            this.entries = sorted.Select(entry => entry.Entry).ToArray();
        }

        /// <summary>
        /// Gets what the file is, as its writer put it.
        /// </summary>
        public string Metadata { get; }

        /// <summary>
        /// Gets the order the file holds its symbol-days in.
        /// </summary>
        public DbnPackOrder Order { get; }

        /// <summary>
        /// Gets how many symbol-days the file holds.
        /// </summary>
        public int SymbolDayCount => this.entries.Length;

        /// <summary>
        /// Gets about how many bytes of heap the index keeps.
        /// </summary>
        public long EstimatedMemoryBytes => (2L * this.Metadata.Length) + (this.entries.Length * 24L) + this.symbols.Sum(symbol => 24L + (2L * symbol.Length)) + (this.firstEntries.Length * 4L);

        /// <summary>
        /// Reads an index from its encoded form
        /// </summary>
        /// <exception cref="InvalidDataException">The bytes are no index</exception>
        public static DbnPackIndex Decode(ReadOnlySpan<byte> indexBytes)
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

                int symbolCount = ReadInt32(indexBytes, ref at);
                List<(string, DbnPackEntry)> entries = new();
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
                        entries.Add((symbol, new DbnPackEntry(day, blockOffset, blockLength, recordCount)));
                    }
                }

                if(at != indexBytes.Length)
                {
                    throw new InvalidDataException(Invariant($"The index ends at byte {at} of {indexBytes.Length}."));
                }

                return new DbnPackIndex(metadata, order, entries);
            }
            catch(Exception ex) when(ex is ArgumentException || ex is IndexOutOfRangeException)
            {
                throw new InvalidDataException(Invariant($"The archive file's index cannot be read: {ex.Message}"), ex);
            }
        }

        /// <summary>
        /// Lists every symbol-day with where it sits, in the order the blocks are in the file
        /// </summary>
        public IEnumerable<(string Symbol, DbnPackEntry Entry)> ListByOffset()
        {
            return Enumerable.Range(0, this.symbols.Length)
                .SelectMany(s => Enumerable.Range(this.firstEntries[s], this.firstEntries[s + 1] - this.firstEntries[s]).Select(i => (this.symbols[s], this.entries[i])))
                .OrderBy(entry => entry.Item2.BlockOffset);
        }

        /// <summary>
        /// Finds where a symbol-day's block sits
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
        /// Encodes the index: the metadata and order, then each symbol with its days, in order
        /// </summary>
        public byte[] Encode()
        {
            using MemoryStream indexStream = new();
            using BinaryWriter writer = new(indexStream, Encoding.UTF8);
            byte[] metadataBytes = Encoding.UTF8.GetBytes(this.Metadata);
            writer.Write(metadataBytes.Length);
            writer.Write(metadataBytes);
            writer.Write((byte)this.Order);
            writer.Write(this.symbols.Length);
            for(int s = 0; s < this.symbols.Length; ++s)
            {
                WriteString(writer, this.symbols[s]);
                writer.Write(this.firstEntries[s + 1] - this.firstEntries[s]);
                for(int i = this.firstEntries[s]; i < this.firstEntries[s + 1]; ++i)
                {
                    writer.Write(this.entries[i].Day);
                    writer.Write(this.entries[i].BlockOffset);
                    writer.Write(this.entries[i].BlockLength);
                    writer.Write(this.entries[i].RecordCount);
                }
            }

            writer.Flush();
            return indexStream.ToArray();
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
