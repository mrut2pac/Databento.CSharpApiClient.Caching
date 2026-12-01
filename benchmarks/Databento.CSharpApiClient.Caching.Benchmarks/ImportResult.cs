using System.Collections.Generic;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// What an import copied and unpacked
    /// </summary>
    internal sealed class ImportResult
    {
        /// <summary>
        /// Gets or sets the files copied from the source cache, its locks left out.
        /// </summary>
        public long SourceFiles { get; set; }

        /// <summary>
        /// Gets or sets the bytes of the files copied from the source cache.
        /// </summary>
        public long SourceBytes { get; set; }

        /// <summary>
        /// Gets or sets the archive files of the copy unpacked into day files; 0 for a source of day files only.
        /// </summary>
        public int ArchiveFilesUnpacked { get; set; }

        /// <summary>
        /// Gets or sets the symbol-days the reference holds, one day file each.
        /// </summary>
        public int DayFiles { get; set; }

        /// <summary>
        /// Gets or sets the bytes of the reference, as copied into the cache the steps measure.
        /// </summary>
        public long DayFileBytes { get; set; }

        /// <summary>
        /// Gets or sets the UTC days with at least one symbol-day, of any schema.
        /// </summary>
        public int Days { get; set; }

        /// <summary>
        /// Gets or sets the datasets and schemas the reference holds, as listed.
        /// </summary>
        public IReadOnlyList<ImportedSchema> Schemas { get; set; }
    }
}
