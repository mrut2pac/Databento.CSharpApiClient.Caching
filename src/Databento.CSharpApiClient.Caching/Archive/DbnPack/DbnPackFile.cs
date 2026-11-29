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
        /// <param name="stream">Writable stream, positioned where the file starts; left open</param>
        /// <param name="metadata">What the file is, in the writer's words, kept in the index for its reader: the cache keeps the file's
        /// identity there, so a renamed or copied file still says what it holds</param>
        /// <param name="order">The order the blocks come in, which the index records so a rebuild can merge new days into them</param>
        /// <param name="blocks">Each symbol-day's block, in <paramref name="order"/>, none twice</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The index written</returns>
        /// <exception cref="ArgumentException">A block comes out of order or twice, or its day is not 1 to 31</exception>
        public static async Task<DbnPackIndex> WriteAsync(Stream stream, string metadata, DbnPackOrder order, IAsyncEnumerable<DbnPackDay> blocks, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(stream);
            ArgumentNullException.ThrowIfNull(metadata);
            ArgumentNullException.ThrowIfNull(blocks);
            if(!DbnPackOrders.IsKnown(order))
            {
                throw new ArgumentOutOfRangeException(nameof(order), order, "No such order.");
            }

            await stream.WriteAsync(Magic, cancellationToken).ConfigureAwait(false);
            long position = Magic.Length;
            List<(string Symbol, DbnPackEntry Entry)> entries = new();
            DbnPackDay previous = null;
            await foreach(DbnPackDay block in blocks.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                if(block.Day < 1 || block.Day > 31)
                {
                    throw new ArgumentException(Invariant($"{block.Symbol} day {block.Day} is not a day of a month."), nameof(blocks));
                }

                // checked as written, so a file never claims an order it does not have, and a symbol-day comes once
                if(previous != null && DbnPackOrders.Compare(order, previous.Symbol, previous.Day, block.Symbol, block.Day) >= 0)
                {
                    throw new ArgumentException(Invariant($"{block.Symbol} day {block.Day} comes after {previous.Symbol} day {previous.Day}, out of {order} order."), nameof(blocks));
                }

                previous = block;
                await stream.WriteAsync(block.Block, cancellationToken).ConfigureAwait(false);
                entries.Add((block.Symbol, new DbnPackEntry((byte)block.Day, position, block.Block.Length, block.RecordCount)));
                position += block.Block.Length;
            }

            DbnPackIndex index = new(metadata, order, entries);
            byte[] encoded = index.Encode();
            await stream.WriteAsync(encoded, cancellationToken).ConfigureAwait(false);

            byte[] trailer = new byte[TrailerLength];
            BinaryPrimitives.WriteInt64LittleEndian(trailer, position);
            BinaryPrimitives.WriteInt32LittleEndian(trailer.AsSpan(sizeof(long)), encoded.Length);
            Magic.CopyTo(trailer, sizeof(long) + sizeof(int));
            await stream.WriteAsync(trailer, cancellationToken).ConfigureAwait(false);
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
    /// <param name="Offset">Offset of the block in the archive file</param>
    /// <param name="Length">Bytes of the block</param>
    /// <param name="RecordCount">Records it holds</param>
    internal readonly record struct DbnPackEntry(byte Day, long Offset, int Length, int RecordCount);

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
            List<int> firsts = new();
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
                firsts.Add(i);
            }

            firsts.Add(sorted.Length);
            this.symbols = symbolList.ToArray();
            this.firstEntries = firsts.ToArray();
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
        public int Count => this.entries.Length;

        /// <summary>
        /// Gets about how many bytes of heap the index keeps.
        /// </summary>
        public long EstimatedMemory => (2L * this.Metadata.Length) + (this.entries.Length * 24L) + this.symbols.Sum(symbol => 24L + (2L * symbol.Length)) + (this.firstEntries.Length * 4L);

        /// <summary>
        /// Reads an index from its encoded form
        /// </summary>
        /// <exception cref="InvalidDataException">The bytes are no index</exception>
        public static DbnPackIndex Decode(ReadOnlySpan<byte> bytes)
        {
            try
            {
                int at = 0;
                int metadataLength = ReadInt32(bytes, ref at);
                string metadata = Encoding.UTF8.GetString(bytes.Slice(at, metadataLength));
                at += metadataLength;
                DbnPackOrder order = (DbnPackOrder)bytes[at];
                at += 1;
                if(!DbnPackOrders.IsKnown(order))
                {
                    throw new InvalidDataException(Invariant($"The archive file's symbol-days are in order {(byte)order}, which this build does not know."));
                }

                int symbolCount = ReadInt32(bytes, ref at);
                List<(string, DbnPackEntry)> entries = new();
                for(int s = 0; s < symbolCount; ++s)
                {
                    string symbol = ReadString(bytes, ref at);
                    int dayCount = ReadInt32(bytes, ref at);
                    for(int d = 0; d < dayCount; ++d)
                    {
                        byte day = bytes[at];
                        at += 1;
                        long offset = BinaryPrimitives.ReadInt64LittleEndian(bytes[at..]);
                        at += sizeof(long);
                        int length = ReadInt32(bytes, ref at);
                        int records = ReadInt32(bytes, ref at);
                        entries.Add((symbol, new DbnPackEntry(day, offset, length, records)));
                    }
                }

                if(at != bytes.Length)
                {
                    throw new InvalidDataException(Invariant($"The index ends at byte {at} of {bytes.Length}."));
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
                .OrderBy(entry => entry.Item2.Offset);
        }

        /// <summary>
        /// Finds where a symbol-day's block sits
        /// </summary>
        /// <returns><c>true</c> when the file holds the day</returns>
        public bool TryLocate(string symbol, int day, out DbnPackEntry entry)
        {
            int s = Array.BinarySearch(this.symbols, symbol, StringComparer.Ordinal);
            if(s >= 0)
            {
                for(int i = this.firstEntries[s]; i < this.firstEntries[s + 1]; ++i)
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
            using MemoryStream stream = new();
            using BinaryWriter writer = new(stream, Encoding.UTF8);
            byte[] metadata = Encoding.UTF8.GetBytes(this.Metadata);
            writer.Write(metadata.Length);
            writer.Write(metadata);
            writer.Write((byte)this.Order);
            writer.Write(this.symbols.Length);
            for(int s = 0; s < this.symbols.Length; ++s)
            {
                WriteString(writer, this.symbols[s]);
                writer.Write(this.firstEntries[s + 1] - this.firstEntries[s]);
                for(int i = this.firstEntries[s]; i < this.firstEntries[s + 1]; ++i)
                {
                    writer.Write(this.entries[i].Day);
                    writer.Write(this.entries[i].Offset);
                    writer.Write(this.entries[i].Length);
                    writer.Write(this.entries[i].RecordCount);
                }
            }

            writer.Flush();
            return stream.ToArray();
        }

        private static void WriteString(BinaryWriter writer, string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            if(bytes.Length > ushort.MaxValue)
            {
                throw new ArgumentException(Invariant($"A symbol of {bytes.Length} UTF-8 bytes is longer than an index holds."), nameof(text));
            }

            writer.Write((ushort)bytes.Length);
            writer.Write(bytes);
        }

        private static string ReadString(ReadOnlySpan<byte> bytes, ref int at)
        {
            int length = BinaryPrimitives.ReadUInt16LittleEndian(bytes[at..]);
            at += sizeof(ushort);
            string text = Encoding.UTF8.GetString(bytes.Slice(at, length));
            at += length;
            return text;
        }

        private static int ReadInt32(ReadOnlySpan<byte> bytes, ref int at)
        {
            int value = BinaryPrimitives.ReadInt32LittleEndian(bytes[at..]);
            at += sizeof(int);
            return value;
        }
    }
}
