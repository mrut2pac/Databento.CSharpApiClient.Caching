using System;

namespace Databento.CSharpApiClient.Caching.Archive
{
    /// <summary>
    /// What holds an archive file open for the catalog's reads: a DbnPack file's handle, or a Parquet file's reader, which keeps its footer
    /// and the row group it last decoded. Its memory counts against the budget of open Parquet files.
    /// </summary>
    internal interface IArchiveFileHandle : IAsyncDisposable
    {
        /// <summary>
        /// Gets about how many bytes of heap the open file keeps: none for a DbnPack handle, whose indexes the catalog keeps apart.
        /// </summary>
        long EstimatedMemoryBytes { get; }
    }
}
