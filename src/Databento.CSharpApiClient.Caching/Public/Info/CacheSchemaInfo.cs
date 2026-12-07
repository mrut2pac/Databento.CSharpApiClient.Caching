using System;
using System.Collections.Generic;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// What a cache holds of one dataset's schema, as <see cref="DatabentoCacheInfo"/> read it from file names and archive indexes, no record decoded
    /// </summary>
    public sealed class CacheSchemaInfo
    {
        internal CacheSchemaInfo(string dataset, string schema)
        {
            this.Dataset = dataset;
            this.Schema = schema;
        }

        /// <summary>
        /// Gets the dataset, as its folder is named, e.g. <c>OPRA.PILLAR</c>.
        /// </summary>
        public string Dataset { get; }

        /// <summary>
        /// Gets the schema, as Databento names it, e.g. <c>cbbo-1m</c>.
        /// </summary>
        public string Schema { get; }

        /// <summary>
        /// Gets the number of DBN day files.
        /// </summary>
        public long DayFileCount { get; internal set; }

        /// <summary>
        /// Gets the size of the day files, in bytes.
        /// </summary>
        public long DayFileBytes { get; internal set; }

        /// <summary>
        /// Gets the number of archive files, full files and deltas, those of retired versions not yet deleted included.
        /// </summary>
        public long ArchiveFileCount { get; internal set; }

        /// <summary>
        /// Gets the size of the archive files, in bytes.
        /// </summary>
        public long ArchiveFileBytes { get; internal set; }

        /// <summary>
        /// Gets the formats of the archive files, in the order of the enum.
        /// </summary>
        public IReadOnlyList<ArchiveFormat> ArchiveFormats { get; internal set; } = Array.Empty<ArchiveFormat>();

        /// <summary>
        /// Gets the number of symbols with at least one cached day.
        /// </summary>
        public long SymbolCount { get; internal set; }

        /// <summary>
        /// Gets the number of symbol-days the cache serves: each day file's, and each of the current archive versions' that no day file also holds. Days cached as empty count.
        /// </summary>
        public long SymbolDayCount { get; internal set; }

        /// <summary>
        /// Gets the first UTC day cached, or <c>null</c> when none is.
        /// </summary>
        public DateOnly? FirstDay { get; internal set; }

        /// <summary>
        /// Gets the last UTC day cached, or <c>null</c> when none is.
        /// </summary>
        public DateOnly? LastDay { get; internal set; }

        /// <summary>
        /// Gets the number of gzipped JSON day files (<c>.json.gz</c>), which versions before 1.7.0 wrote and this version ignores: their days are downloaded again when asked for.
        /// </summary>
        public long LegacyFileCount { get; internal set; }

        /// <summary>
        /// Gets the number of temporary files, which a stopped write or compaction leaves and the next compaction deletes.
        /// </summary>
        public long TemporaryFileCount { get; internal set; }

        /// <summary>
        /// Gets the archive files whose index could not be read, under the cache root, each with why; their days are left out of the counts.
        /// </summary>
        public IReadOnlyList<string> UnreadableArchiveFiles { get; internal set; } = Array.Empty<string>();
    }
}
