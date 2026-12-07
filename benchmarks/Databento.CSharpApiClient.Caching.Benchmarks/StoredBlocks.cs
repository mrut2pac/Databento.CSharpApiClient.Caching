using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Archive.DbnPack;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// The DbnPack files compaction wrote for one dataset and schema of the run's cache, open to read a symbol-day's stored blocks as a server would send them, undecoded
    /// </summary>
    internal sealed class StoredBlocks : IDisposable
    {
        private readonly List<DbnPackReader> readers;

        private readonly Dictionary<DayKey, DbnPackReader> readerByDay;

        private StoredBlocks(List<DbnPackReader> readers, Dictionary<DayKey, DbnPackReader> readerByDay)
        {
            this.readers = readers;
            this.readerByDay = readerByDay;
        }

        /// <summary>
        /// Gets whether the cache holds no DbnPack file of the dataset and schema, as when the run did not compact it to DbnPack.
        /// </summary>
        public bool IsEmpty => this.readers.Count == 0;

        /// <summary>
        /// Opens every DbnPack file of a dataset and schema of a cache and indexes its symbol-days
        /// </summary>
        /// <param name="cacheRoot">The cache root</param>
        /// <param name="dataset">The dataset</param>
        /// <param name="schema">The schema</param>
        /// <param name="cancellationToken">Cancellation token</param>
        public static async Task<StoredBlocks> OpenAsync(string cacheRoot, string dataset, string schema, CancellationToken cancellationToken)
        {
            List<DbnPackReader> readers = new();
            Dictionary<DayKey, DbnPackReader> readerByDay = new();
            string folder = Path.Combine(cacheRoot, dataset, schema);
            string[] paths = Directory.Exists(folder)
                ? ArchiveFileName.ListArchiveFiles(folder, SearchOption.AllDirectories)
                    .Where(path => path.EndsWith(ArchiveFileName.DbnPackExtension, StringComparison.Ordinal))
                    .Order(StringComparer.Ordinal)
                    .ToArray()
                : Array.Empty<string>();
            try
            {
                foreach(string path in paths)
                {
                    DbnPackReader reader = await DbnPackReader.OpenAsync(path, cancellationToken).ConfigureAwait(false);
                    readers.Add(reader);
                    ArchiveFileIdentity identity = ArchiveIndex.FromJson(reader.Index.Metadata).Identity;
                    foreach(DbnPackSymbolEntry entry in reader.Index.ListByOffset())
                    {
                        // a fresh compaction writes each group-month once, so a symbol-day in two files is a leftover file nobody can say which to trust
                        if(!readerByDay.TryAdd(new DayKey(entry.Symbol, new DateTime(identity.Year, identity.Month, entry.Entry.Day, 0, 0, 0, DateTimeKind.Utc)), reader))
                        {
                            throw new InvalidDataException(Invariant($"{entry.Symbol} {identity.Year}-{identity.Month:00}-{entry.Entry.Day:00} is in two DbnPack files of {folder}."));
                        }
                    }
                }
            }
            catch
            {
                readers.ForEach(reader => reader.Dispose());
                throw;
            }

            return new StoredBlocks(readers, readerByDay);
        }

        /// <summary>
        /// Reads the stored slice blocks a response of a symbol-day needs, as they are: every slice for a whole day, the slices an hour falls in for an hour, and any later slice that holds
        /// a record of them, as <see cref="DbnPackReader.ReadBlocksAsync"/> reads them for a range
        /// </summary>
        /// <param name="day">The symbol-day and the window asked for</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The blocks, each with the index in the day of its first record, or <c>null</c> when no file holds the symbol-day</returns>
        /// <exception cref="InvalidDataException">The blocks read are not those the index names</exception>
        public async Task<StoredRead> ReadAsync(TransportDay day, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(day);
            SymbolDay symbolDay = day.SymbolDay ?? throw new ArgumentException("The day names no symbol-day.", nameof(day));
            if(!this.readerByDay.TryGetValue(new DayKey(symbolDay.Symbol, symbolDay.Day.Date), out DbnPackReader reader)
                || !reader.Index.TryLocate(symbolDay.Symbol, symbolDay.Day.Day, out DbnPackEntry entry))
            {
                return null;
            }

            int firstSlice = 0;
            int lastSlice = int.MaxValue;
            if(day.HourStart.HasValue)
            {
                // as the library's range read cuts it: a whole-day slice is numbered 0, so an hour of it reads the day's one block, and a time past the day's end is in its last slice;
                // an hour before the day, as of a day with no record in any hour, asks for no slice
                long sliceTicks = DbnPackSliceLengths.GetDuration(reader.Index.SliceLength).Ticks;
                int lastOfDay = DbnPackSliceLengths.GetSliceCount(reader.Index.SliceLength) - 1;
                long from = day.HourStart.Value.Ticks - symbolDay.Day.Date.Ticks;
                long to = from + TimeSpan.TicksPerHour - 1;
                firstSlice = to < 0 ? 0 : (int)Math.Min(Math.Max(from, 0) / sliceTicks, lastOfDay);
                lastSlice = to < 0 ? -1 : (int)Math.Min(to / sliceTicks, lastOfDay);
            }

            // the blocks ReadBlocksAsync reads, as its rule picks them, with where each one's records start in the day
            DbnPackBlock[] blocks = reader.Index.GetBlocks(entry).ToArray();
            List<int> firstRecords = new();
            List<int> recordCounts = new();
            int dayRecord = 0;
            for(int index = 1; index < blocks.Length; ++index)
            {
                bool isRead = (blocks[index].SliceNumber >= firstSlice && blocks[index].SliceNumber <= lastSlice) || (blocks[index].SliceNumber > lastSlice && blocks[index].HoldsEarlierRecords);
                if(isRead)
                {
                    firstRecords.Add(dayRecord);
                    recordCounts.Add(blocks[index].RecordCount);
                }

                dayRecord += blocks[index].RecordCount;
            }

            DbnPackDayBlocks read = await reader.ReadBlocksAsync(symbolDay.Symbol, symbolDay.Day.Day, firstSlice, lastSlice, cancellationToken).ConfigureAwait(false);
            if(read.SliceBlocks.Count != firstRecords.Count)
            {
                throw new InvalidDataException(Invariant($"{symbolDay.Symbol} {symbolDay.Day:yyyy-MM-dd} read {read.SliceBlocks.Count} blocks, its index {firstRecords.Count}."));
            }

            return new StoredRead(read.SliceBlocks, firstRecords, recordCounts);
        }

        public void Dispose()
        {
            this.readers.ForEach(reader => reader.Dispose());
        }

        private readonly record struct DayKey(string Symbol, DateTime Day);
    }

    /// <summary>
    /// A symbol-day's stored slice blocks as read, undecoded, the index in the day of each one's first record, and each one's record count as the file's index gives it, read without decoding
    /// </summary>
    internal sealed record StoredRead(IReadOnlyList<ReadOnlyMemory<byte>> SliceBlocks, IReadOnlyList<int> FirstRecords, IReadOnlyList<int> RecordCounts);
}
