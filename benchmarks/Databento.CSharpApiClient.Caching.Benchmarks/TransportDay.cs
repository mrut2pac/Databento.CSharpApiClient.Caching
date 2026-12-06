using System;
using System.Collections.Generic;
using System.Linq;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// A symbol-day as the transport step sends it: the records of its day file's DBN, without its header, and how many of them each slice of a DbnPack file holds, as compaction cuts them today
    /// </summary>
    internal sealed class TransportDay
    {
        /// <summary>
        /// Makes a symbol-day of a day file's DBN and the record counts of its slices
        /// </summary>
        /// <param name="dbnBytes">The day file's DBN, uncompressed, header and records</param>
        /// <param name="recordsOffset">Where its records start</param>
        /// <param name="sliceRecordCounts">How many records each slice holds, in order</param>
        /// <param name="symbolDay">The symbol-day the day file holds</param>
        /// <param name="dayFilterTicks">The filter time of each record of the whole day file, in its order, <see cref="long.MinValue"/> for a record of none</param>
        /// <param name="hourStart">The UTC hour the records were kept for, or <c>null</c> for the whole day</param>
        public TransportDay(byte[] dbnBytes, int recordsOffset, IReadOnlyList<int> sliceRecordCounts, SymbolDay symbolDay = null, long[] dayFilterTicks = null, DateTime? hourStart = null)
        {
            ArgumentNullException.ThrowIfNull(dbnBytes);
            this.Records = dbnBytes.AsMemory(recordsOffset);
            this.SliceRecordCounts = sliceRecordCounts ?? throw new ArgumentNullException(nameof(sliceRecordCounts));
            this.SymbolDay = symbolDay;
            this.DayFilterTicks = dayFilterTicks ?? Array.Empty<long>();
            this.HourStart = hourStart;
        }

        /// <summary>
        /// Gets the symbol-day the day file holds, <c>null</c> when it was not given.
        /// </summary>
        public SymbolDay SymbolDay { get; }

        /// <summary>
        /// Gets the filter time of each record of the whole day file, in its order and in ticks, <see cref="long.MinValue"/> for a record of none: what a client reads from each record
        /// to keep only the window it asked for.
        /// </summary>
        public IReadOnlyList<long> DayFilterTicks { get; }

        /// <summary>
        /// Gets the UTC hour <see cref="Records"/> were kept for, <c>null</c> when they are the whole day; <see cref="DateTime.MinValue"/> for an hour of a day with no record in any hour.
        /// </summary>
        public DateTime? HourStart { get; }

        /// <summary>
        /// Gets the records, as DBN holds them after its header, each starting with its length in 4-byte units.
        /// </summary>
        public ReadOnlyMemory<byte> Records { get; }

        /// <summary>
        /// Gets the size of a record in bytes, the same for every record of a schema; 0 for a day of no records.
        /// </summary>
        public int RecordSize => this.Records.IsEmpty ? 0 : this.Records.Span[0] * 4;

        /// <summary>
        /// Gets how many records each slice holds, in order: one slice for a schema the cache keeps in whole-day blocks, one for each 15 minutes with records for a 1-second schema.
        /// </summary>
        public IReadOnlyList<int> SliceRecordCounts { get; }

        /// <summary>
        /// Gets the number of records.
        /// </summary>
        public int RecordCount => this.SliceRecordCounts.Sum();
    }
}
