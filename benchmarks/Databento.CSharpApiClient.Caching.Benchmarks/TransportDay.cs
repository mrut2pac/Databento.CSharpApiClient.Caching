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
        public TransportDay(byte[] dbnBytes, int recordsOffset, IReadOnlyList<int> sliceRecordCounts)
        {
            ArgumentNullException.ThrowIfNull(dbnBytes);
            this.Records = dbnBytes.AsMemory(recordsOffset);
            this.SliceRecordCounts = sliceRecordCounts ?? throw new ArgumentNullException(nameof(sliceRecordCounts));
        }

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
