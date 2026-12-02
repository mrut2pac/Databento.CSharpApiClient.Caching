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

namespace Databento.CSharpApiClient.Caching.Archive
{
    /// <summary>
    /// Writes the cache's archive files in the <see cref="ArchiveFormat.DbnPack"/> format: each symbol-day's records encoded as the DBN its
    /// day file holds, then as a block (see <see cref="DbnBlock"/>), and the file's identity kept as its index's metadata, so the file says
    /// what it holds wherever it is copied. The format itself knows nothing of the cache; this class and
    /// <see cref="DbnPackArchiveReader{TSource, TRecord}"/> are where the two meet.
    /// </summary>
    internal static class DbnPackArchive
    {
        /// <summary>
        /// Writes a file of the symbol-days, in the order given, which must be the block order's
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
        public static async Task<ArchiveIndex> WriteAsync<TSource, TRecord>(Stream dbnPackStream, DayFileFormat<TSource, TRecord> dayFileFormat, ArchiveFileIdentity identity, DbnBlockOrder order, IAsyncEnumerable<ArchiveSymbolDay<TSource>> symbolDays, CancellationToken cancellationToken)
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
            await DbnPackFile.WriteAsync(dbnPackStream, ToIdentityJson(identity), ToDbnPackOrder(order), EncodeDbnPackDaysAsync(dayFileFormat, identity, symbolDays, entries, cancellationToken), cancellationToken).ConfigureAwait(false);
            return new ArchiveIndex(identity, entries);
        }

        /// <summary>
        /// Gets the format's block order for the option's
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
        /// Gets the identity as the index's metadata keeps it: the cache's index JSON of the identity, with no symbol-days
        /// </summary>
        internal static string ToIdentityJson(ArchiveFileIdentity identity)
        {
            return new ArchiveIndex(identity, Array.Empty<ArchiveIndexEntry>()).ToJson();
        }

        private static async IAsyncEnumerable<DbnPackDay> EncodeDbnPackDaysAsync<TSource, TRecord>(DayFileFormat<TSource, TRecord> dayFileFormat, ArchiveFileIdentity identity, IAsyncEnumerable<ArchiveSymbolDay<TSource>> symbolDays, List<ArchiveIndexEntry> entries, [EnumeratorCancellation] CancellationToken cancellationToken)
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
                byte[] dbnBytes = await DayFile.EncodeDbnAsync(dayFileFormat, identity.Dataset, symbolDay.Symbol, symbolDay.Date, records, cancellationToken).ConfigureAwait(false);
                entries.Add(new ArchiveIndexEntry(symbolDay.Symbol, symbolDay.Date.Day, records.Length));
                yield return new DbnPackDay(symbolDay.Symbol, symbolDay.Date.Day, records.Length, DbnBlock.FromDbn(dbnBytes));
            }
        }
    }

    /// <summary>
    /// Reads symbol-days from an open <see cref="ArchiveFormat.DbnPack"/> archive file of the cache, its records parsed from each block's
    /// DBN as a day file's are. Reads take no lock, so concurrent callers share one reader.
    /// </summary>
    /// <typeparam name="TSource">Record interface</typeparam>
    /// <typeparam name="TRecord">Record type a read returns</typeparam>
    internal sealed class DbnPackArchiveReader<TSource, TRecord> : IArchiveFileReader<TRecord>
        where TSource : class, IRecord
        where TRecord : class, TSource
    {
        private readonly DbnPackReader reader;

        private readonly DayFileFormat<TSource, TRecord> dayFileFormat;

        private DbnPackArchiveReader(DbnPackReader reader, DayFileFormat<TSource, TRecord> dayFileFormat, ArchiveIndex index)
        {
            this.reader = reader;
            this.dayFileFormat = dayFileFormat;
            this.Index = index;
            this.EstimatedMemoryBytes = reader.Index.EstimatedMemoryBytes + ((long)index.Entries.Count * ArchiveFile.BytesPerIndexedDay);
        }

        /// <inheritdoc/>
        public ArchiveIndex Index { get; }

        /// <summary>
        /// Gets about how many bytes of heap the open file keeps: the format's index of where each block sits, and the cache's index of the
        /// same symbol-days.
        /// </summary>
        public long EstimatedMemoryBytes { get; }

        /// <summary>
        /// Opens a file and reads its index
        /// </summary>
        /// <exception cref="FileNotFoundException">The file is gone</exception>
        /// <exception cref="InvalidDataException">The file is no DbnPack file of the cache, or its index disagrees with its blocks</exception>
        public static async Task<DbnPackArchiveReader<TSource, TRecord>> OpenAsync(string path, DayFileFormat<TSource, TRecord> dayFileFormat)
        {
            ArgumentNullException.ThrowIfNull(dayFileFormat);
            DbnPackReader reader = await DbnPackReader.OpenAsync(path, CancellationToken.None).ConfigureAwait(false);
            try
            {
                ArchiveFileIdentity identity = ArchiveIndex.FromJson(reader.Index.Metadata).Identity;
                if(identity.Format != ArchiveFormat.DbnPack || !string.Equals(identity.Schema, dayFileFormat.Schema, StringComparison.Ordinal))
                {
                    throw new InvalidDataException(Invariant($"{Path.GetFileName(path)} says it is a {identity.Format} file of {identity.Schema}, not a DbnPack file of {dayFileFormat.Schema}."));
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

                return new DbnPackArchiveReader<TSource, TRecord>(reader, dayFileFormat, index);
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

            byte[] dbnBytes = await this.reader.ReadDbnAsync(symbol, date.Day, CancellationToken.None).ConfigureAwait(false);

            // sized by the block, not the index's count, which a corrupt file could make anything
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

            return records.Count == location.RecordCount
                ? records.ToArray()
                : throw new InvalidDataException(Invariant($"{symbol} {date:yyyy-MM-dd} holds {records.Count} records, the index {location.RecordCount}."));
        }

        /// <inheritdoc/>
        public ValueTask DisposeAsync()
        {
            this.reader.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
