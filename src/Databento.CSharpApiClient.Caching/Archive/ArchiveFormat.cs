namespace Databento.CSharpApiClient.Caching.Archive
{
    /// <summary>
    /// The format an archive file is written in, told by its file name's extension
    /// </summary>
    internal enum ArchiveFormat
    {
        /// <summary>
        /// Apache Parquet: a column per field, a symbol-day's rows found through the index in the file's key-value metadata.
        /// </summary>
        Parquet = 0,
    }
}
