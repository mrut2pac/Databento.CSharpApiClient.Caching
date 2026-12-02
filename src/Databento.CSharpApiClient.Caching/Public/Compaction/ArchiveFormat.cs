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
        /// DbnPack, <c>.dbnpack</c>: each symbol-day blocks of DBN, its header and its time slices, transformed and shuffled before zstd,
        /// found through an index, for fast reads of whole symbol-days or parts of them; rebuilt by each compaction that changes it, the
        /// days it keeps copied as their blocks.
        /// </summary>
        DbnPack = 1,
    }
}
