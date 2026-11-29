namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// The format a cache's archive files are written in, one per cache, recorded in its <c>metadata.json</c>; the client reads either
    /// </summary>
    public enum ArchiveFormat
    {
        /// <summary>
        /// Apache Parquet, <c>.parquet</c>: a column per field, readable by analytics tools, with deltas over a full file.
        /// </summary>
        Parquet = 0,

        /// <summary>
        /// DbnBlocks, <c>.dbnblk</c>: each symbol-day a block of DBN, shuffled and delta-encoded before zstd, found through an index, for
        /// fast reads of whole symbol-days; rebuilt whole by each compaction that changes it.
        /// </summary>
        DbnBlocks = 1,
    }
}
