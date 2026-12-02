using System;
using System.IO;
using System.Threading.Tasks;

namespace Databento.CSharpApiClient.Caching.Archive
{
    /// <summary>
    /// Reads symbol-days from an open archive file, whatever its format: what the catalog, compaction and unpacking need of one. Concurrent
    /// callers can share a reader; dispose it once no read is under way. Reading days in the order of <see cref="ArchiveIndex.Entries"/> is
    /// the fastest, as unpacking and compaction read them.
    /// </summary>
    /// <typeparam name="TRecord">Record type a read returns</typeparam>
    internal interface IArchiveFileReader<TRecord> : IAsyncDisposable
        where TRecord : class
    {
        /// <summary>
        /// Gets the index of the file: what it is, and every symbol-day it holds with its record count.
        /// </summary>
        ArchiveIndex Index { get; }

        /// <summary>
        /// Gets about how many bytes of heap the open file keeps.
        /// </summary>
        long EstimatedMemoryBytes { get; }

        /// <summary>
        /// Reads one symbol-day, or the part of it a range covers
        /// </summary>
        /// <param name="symbol">Databento raw symbol</param>
        /// <param name="date">UTC day, in the file's month</param>
        /// <param name="range">The time range wanted, by the schema's filter time, or <c>null</c> for the whole day. A file read in slices
        /// reads only the slices the range covers; the records returned then include every record of the day inside the range, and may
        /// include others, which the caller trims.</param>
        /// <returns>The day's records, each carrying <paramref name="symbol"/>; empty for a day cached as empty (saved, holding no records),
        /// or <c>null</c> when the file does not hold the day</returns>
        /// <exception cref="InvalidDataException">What the index points at does not hold the day's records</exception>
        /// <exception cref="ObjectDisposedException">The reader is disposed, such as by another request that closed the files of the archive
        /// version this one was read from; the archive catalog opens the file again on this exception alone</exception>
        Task<TRecord[]> ReadSymbolDayAsync(string symbol, DateTime date, ArchiveTimeRange? range = null);
    }

    /// <summary>
    /// A time range of a read, by the schema's filter time
    /// </summary>
    /// <param name="StartUtc">Start, inclusive</param>
    /// <param name="EndUtc">End, exclusive</param>
    internal readonly record struct ArchiveTimeRange(DateTime StartUtc, DateTime EndUtc);
}
