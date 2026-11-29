using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive.DbnBlocks;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.DataModel;

namespace Databento.CSharpApiClient.Caching.Archive
{
    /// <summary>
    /// Writes the cache's archive files in the <see cref="ArchiveFormat.DbnBlocks"/> format: each symbol-day's records encoded as the DBN its
    /// day file holds, then as a block (see <see cref="DbnBlock"/>), and the file's identity kept as its index's metadata, so the file says
    /// what it holds wherever it is copied. The format itself knows nothing of the cache; this class and
    /// <see cref="DbnBlocksArchiveReader{TSource, TRecord}"/> are where the two meet.
    /// </summary>
    internal static class DbnBlocksArchive
    {
        /// <summary>
        /// Writes a file of the symbol-days, in the order given, which must be the block order's
        /// </summary>
        /// <typeparam name="TSource">Record interface</typeparam>
        /// <typeparam name="TRecord">Record type of the schema's day files</typeparam>
        /// <param name="stream">Writable stream, positioned where the file starts; left open</param>
        /// <param name="format">The schema's day files</param>
        /// <param name="identity">What the file is; its format must be DbnBlocks</param>
        /// <param name="order">The order the symbol-days come in</param>
        /// <param name="symbolDays">The symbol-days, each in the file's month, in <paramref name="order"/>, none twice</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The index of the file written</returns>
        /// <exception cref="ArgumentException">The identity is of another format, or a symbol-day comes out of order or twice</exception>
        /// <exception cref="InvalidDataException">A record holds a value DBN cannot hold</exception>
        public static async Task<ArchiveIndex> WriteAsync<TSource, TRecord>(Stream stream, DayFileFormat<TSource, TRecord> format, ArchiveFileIdentity identity, DbnBlockOrder order, IAsyncEnumerable<ArchiveSymbolDay<TSource>> symbolDays, CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            ArgumentNullException.ThrowIfNull(format);
            ArgumentNullException.ThrowIfNull(identity);
            if(identity.Format != ArchiveFormat.DbnBlocks)
            {
                throw new ArgumentException(Invariant($"A DbnBlocks file cannot be of format {identity.Format}."), nameof(identity));
            }

            List<ArchiveIndexEntry> entries = new();
            await DbnBlocksFile.WriteAsync(stream, IdentityJson(identity), ToBlocksOrder(order), EncodeAsync(format, identity, symbolDays, entries, cancellationToken), cancellationToken).ConfigureAwait(false);
            return new ArchiveIndex(identity, entries);
        }

        /// <summary>
        /// Gets the format's block order for the option's
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">No such order</exception>
        public static DbnBlocksOrder ToBlocksOrder(DbnBlockOrder order)
        {
            return order switch
            {
                DbnBlockOrder.BySymbolThenDay => DbnBlocksOrder.BySymbolThenDay,
                DbnBlockOrder.ByDayThenSymbol => DbnBlocksOrder.ByDayThenSymbol,
                _ => throw new ArgumentOutOfRangeException(nameof(order), order, "No such block order."),
            };
        }

        /// <summary>
        /// Gets the identity as the index's metadata keeps it: the cache's index JSON of the identity, with no symbol-days
        /// </summary>
        internal static string IdentityJson(ArchiveFileIdentity identity)
        {
            return new ArchiveIndex(identity, Array.Empty<ArchiveIndexEntry>()).ToJson();
        }

        private static async IAsyncEnumerable<DbnBlocksDay> EncodeAsync<TSource, TRecord>(DayFileFormat<TSource, TRecord> format, ArchiveFileIdentity identity, IAsyncEnumerable<ArchiveSymbolDay<TSource>> symbolDays, List<ArchiveIndexEntry> entries, [EnumeratorCancellation] CancellationToken cancellationToken)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            await foreach(ArchiveSymbolDay<TSource> symbolDay in symbolDays.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                if(symbolDay.Date.Year != identity.Year || symbolDay.Date.Month != identity.Month)
                {
                    throw new ArgumentException(Invariant($"{symbolDay.Symbol} {symbolDay.Date:yyyy-MM-dd} is not in {identity.Year}-{identity.Month:00}, the month of the file."), nameof(symbolDays));
                }

                // the day files' records are the DBN record type, read from day files or from an archive file
                TRecord[] records = symbolDay.Records.Cast<TRecord>().ToArray();
                byte[] dbn = await DayFile.EncodeDbnAsync(format, identity.Dataset, symbolDay.Symbol, symbolDay.Date, records, cancellationToken).ConfigureAwait(false);
                entries.Add(new ArchiveIndexEntry(symbolDay.Symbol, symbolDay.Date.Day, records.Length));
                yield return new DbnBlocksDay(symbolDay.Symbol, symbolDay.Date.Day, records.Length, DbnBlock.FromDbn(dbn));
            }
        }
    }

    /// <summary>
    /// Reads symbol-days from an open <see cref="ArchiveFormat.DbnBlocks"/> archive file of the cache, its records parsed from each block's
    /// DBN as a day file's are. Reads take no lock, so concurrent callers share one reader.
    /// </summary>
    /// <typeparam name="TSource">Record interface</typeparam>
    /// <typeparam name="TRecord">Record type a read returns</typeparam>
    internal sealed class DbnBlocksArchiveReader<TSource, TRecord> : IArchiveFileReader<TRecord>
        where TSource : class, IRecord
        where TRecord : class, TSource
    {
        private readonly DbnBlocksReader reader;

        private readonly DayFileFormat<TSource, TRecord> format;

        private DbnBlocksArchiveReader(DbnBlocksReader reader, DayFileFormat<TSource, TRecord> format, ArchiveIndex index)
        {
            this.reader = reader;
            this.format = format;
            this.Index = index;
            this.EstimatedMemory = reader.Index.EstimatedMemory + ((long)index.Entries.Count * ArchiveFile.BytesPerIndexedDay);
        }

        /// <inheritdoc/>
        public ArchiveIndex Index { get; }

        /// <summary>
        /// Gets about how many bytes of heap the open file keeps: the format's index of where each block sits, and the cache's index of the
        /// same symbol-days.
        /// </summary>
        public long EstimatedMemory { get; }

        /// <summary>
        /// Opens a file and reads its index
        /// </summary>
        /// <exception cref="FileNotFoundException">The file is gone</exception>
        /// <exception cref="InvalidDataException">The file is no DbnBlocks file of the cache, or its index disagrees with its blocks</exception>
        public static async Task<DbnBlocksArchiveReader<TSource, TRecord>> OpenAsync(string path, DayFileFormat<TSource, TRecord> format)
        {
            ArgumentNullException.ThrowIfNull(format);
            DbnBlocksReader reader = await DbnBlocksReader.OpenAsync(path, CancellationToken.None).ConfigureAwait(false);
            try
            {
                ArchiveFileIdentity identity = ArchiveIndex.FromJson(reader.Index.Metadata).Identity;
                if(identity.Format != ArchiveFormat.DbnBlocks || !string.Equals(identity.Schema, format.Schema, StringComparison.Ordinal))
                {
                    throw new InvalidDataException(Invariant($"{Path.GetFileName(path)} says it is a {identity.Format} file of {identity.Schema}, not a DbnBlocks file of {format.Schema}."));
                }

                ArchiveIndex index;
                try
                {
                    index = new ArchiveIndex(identity, reader.Index.ListByOffset().Select(entry => new ArchiveIndexEntry(entry.Symbol, entry.Entry.Day, entry.Entry.RecordCount)));
                }
                catch(ArgumentException ex)
                {
                    throw new InvalidDataException(Invariant($"{Path.GetFileName(path)} lists a symbol-day {identity.Year}-{identity.Month:00} cannot hold: {ex.Message}"), ex);
                }

                return new DbnBlocksArchiveReader<TSource, TRecord>(reader, format, index);
            }
            catch
            {
                reader.Dispose();
                throw;
            }
        }

        /// <inheritdoc/>
        public async Task<TRecord[]> ReadSymbolDayAsync(string symbol, DateTime date)
        {
            ArchiveFileIdentity identity = this.Index.Identity;
            if(date.Year != identity.Year || date.Month != identity.Month)
            {
                throw new ArgumentException(Invariant($"{date:yyyy-MM-dd} is not in {identity.Year}-{identity.Month:00}, the month of this file."), nameof(date));
            }

            if(!this.Index.TryLocate(symbol, date.Day, out ArchiveDayLocation location))
            {
                return null;
            }

            byte[] dbn = await this.reader.ReadDbnAsync(symbol, date.Day, CancellationToken.None).ConfigureAwait(false);
            TRecord[] records = new TRecord[location.RecordCount];
            int read = 0;
            using(MemoryStream stream = new(dbn, writable: false))
            {
                try
                {
                    await foreach(TRecord record in this.format.ReadDbn(stream, CancellationToken.None).ConfigureAwait(false))
                    {
                        if(read == records.Length)
                        {
                            throw new InvalidDataException(Invariant($"{symbol} {date:yyyy-MM-dd} holds more than the {records.Length} records the index lists."));
                        }

                        records[read++] = record;
                    }
                }
                catch(EndOfStreamException ex)
                {
                    throw new InvalidDataException(Invariant($"{symbol} {date:yyyy-MM-dd} is no DBN of {this.format.Schema}: {ex.Message}"), ex);
                }
            }

            return read == records.Length
                ? records
                : throw new InvalidDataException(Invariant($"{symbol} {date:yyyy-MM-dd} holds {read} records, the index {records.Length}."));
        }

        /// <inheritdoc/>
        public ValueTask DisposeAsync()
        {
            this.reader.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
