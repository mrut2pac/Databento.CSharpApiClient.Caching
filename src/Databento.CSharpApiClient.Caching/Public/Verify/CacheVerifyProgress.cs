using System;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// Where a verify run is as it finishes a month folder, told through <see cref="CacheVerifierOptions.Progress"/>
    /// </summary>
    public sealed class CacheVerifyProgress
    {
        internal CacheVerifyProgress(string relativeDirectory, int foldersChecked, int plannedFolders, int failureCount, TimeSpan elapsed)
        {
            this.RelativeDirectory = relativeDirectory;
            this.FoldersChecked = foldersChecked;
            this.PlannedFolders = plannedFolders;
            this.FailureCount = failureCount;
            this.Elapsed = elapsed;
        }

        /// <summary>
        /// Gets the month folder just read, under the cache root, e.g. <c>OPRA.PILLAR\cbbo-1m\2026\10</c>.
        /// </summary>
        public string RelativeDirectory { get; }

        /// <summary>
        /// Gets the number of month folders read so far, this one included.
        /// </summary>
        public int FoldersChecked { get; }

        /// <summary>
        /// Gets the number of month folders the run reads.
        /// </summary>
        public int PlannedFolders { get; }

        /// <summary>
        /// Gets the number of failures found so far.
        /// </summary>
        public int FailureCount { get; }

        /// <summary>
        /// Gets the time since the run started.
        /// </summary>
        public TimeSpan Elapsed { get; }
    }
}
