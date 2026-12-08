using System;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// Where a read of a cache by <see cref="DatabentoCacheInfo"/> is as it finishes a month folder, and the schema that folder completes, if any. The folders are read one after
    /// another, a dataset's schema at a time, so a schema's totals are final once its last folder is read.
    /// </summary>
    public sealed class CacheInfoProgress
    {
        internal CacheInfoProgress(string relativeDirectory, int foldersRead, int plannedFolders, TimeSpan elapsed, CacheSchemaInfo completedSchema)
        {
            this.RelativeDirectory = relativeDirectory;
            this.FoldersRead = foldersRead;
            this.PlannedFolders = plannedFolders;
            this.Elapsed = elapsed;
            this.CompletedSchema = completedSchema;
        }

        /// <summary>
        /// Gets the month folder just read, relative to the cache root: its dataset, schema, year and month folders, joined with the platform's separator.
        /// </summary>
        public string RelativeDirectory { get; }

        /// <summary>
        /// Gets the number of month folders read so far, this one included.
        /// </summary>
        public int FoldersRead { get; }

        /// <summary>
        /// Gets the number of month folders the read goes through, counted before it starts.
        /// </summary>
        public int PlannedFolders { get; }

        /// <summary>
        /// Gets the time since the read started.
        /// </summary>
        public TimeSpan Elapsed { get; }

        /// <summary>
        /// Gets the schema this folder was the last of, with its final totals, as the report lists it, or <c>null</c> when the schema has more folders to read.
        /// </summary>
        public CacheSchemaInfo CompletedSchema { get; }
    }
}
