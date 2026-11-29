namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// The compression of an export's Parquet columns
    /// </summary>
    public enum ExportCompression
    {
        /// <summary>
        /// Zstandard, as the cache's own Parquet files use: the smallest files, read by every current Parquet reader.
        /// </summary>
        Zstd = 0,

        /// <summary>
        /// Snappy: larger files, fast to read, and the default of many analytics tools.
        /// </summary>
        Snappy = 1,

        /// <summary>
        /// Gzip: for readers that know no other codec.
        /// </summary>
        Gzip = 2,

        /// <summary>
        /// No compression.
        /// </summary>
        None = 3,
    }
}
