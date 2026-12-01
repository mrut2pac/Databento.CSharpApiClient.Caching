using System;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// Where one of an import's copies is: the source into the reference, or the reference into the cache
    /// </summary>
    internal sealed class ImportCopyProgress
    {
        /// <summary>
        /// Gets or sets what is copied, e.g. <c>the source into the reference</c>.
        /// </summary>
        public string Copy { get; set; }

        /// <summary>
        /// Gets or sets the files copied so far.
        /// </summary>
        public long FilesDone { get; set; }

        /// <summary>
        /// Gets or sets the files to copy.
        /// </summary>
        public long Files { get; set; }

        /// <summary>
        /// Gets or sets the bytes copied so far.
        /// </summary>
        public long BytesDone { get; set; }

        /// <summary>
        /// Gets or sets the bytes to copy.
        /// </summary>
        public long Bytes { get; set; }

        /// <summary>
        /// Gets or sets the time the copy has taken so far.
        /// </summary>
        public TimeSpan Elapsed { get; set; }

        /// <summary>
        /// Gets the percent of the bytes copied.
        /// </summary>
        public double PercentDone => 100.0 * this.BytesDone / Math.Max(1, this.Bytes);

        /// <summary>
        /// Gets the time left at the rate so far, or <c>null</c> before the first file is copied.
        /// </summary>
        public TimeSpan? EstimatedRemaining => this.BytesDone > 0 ? this.Elapsed * ((double)(this.Bytes - this.BytesDone) / this.BytesDone) : null;
    }
}
