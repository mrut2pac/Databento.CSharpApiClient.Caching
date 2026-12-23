using System;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// Settings of a <see cref="DatabentoCacheVerifier"/> run: the cache, which of its files to read, and how far
    /// </summary>
    public sealed class CacheVerifierOptions
    {
        /// <summary>
        /// Gets or sets the cache's root folder. Required.
        /// </summary>
        public string CacheRoot { get; set; }

        /// <summary>
        /// Gets or sets the only dataset read, as its folder is named, e.g. <c>OPRA.PILLAR</c>; <c>null</c> for every dataset.
        /// </summary>
        public string Dataset { get; set; }

        /// <summary>
        /// Gets or sets the only schema read, as Databento names it, e.g. <c>cbbo-1m</c>; <c>null</c> for every schema.
        /// </summary>
        public string Schema { get; set; }

        /// <summary>
        /// Gets or sets the first UTC day read; <c>null</c> for the earliest. An archive file is read when its month holds a day in range, and only its days in range are decoded.
        /// </summary>
        public DateOnly? FirstDay { get; set; }

        /// <summary>
        /// Gets or sets the last UTC day read, inclusive; <c>null</c> for the latest.
        /// </summary>
        public DateOnly? LastDay { get; set; }

        /// <summary>
        /// Gets or sets whether only each file's header is read: a day file's zstd frame header, and an archive file's index, opened and read whole. No record is decoded,
        /// so the run takes a fraction of a full one's time, but a block or row group gone bad on disk is found only by a full run.
        /// </summary>
        public bool CountsOnly { get; set; }

        /// <summary>
        /// Gets or sets a backup store whose every backup is read whole as a tar and checked against the SHA-256 it was stored with and against its manifest, the parts of a split one
        /// against each other; <c>null</c> to check no backups.
        /// </summary>
        public IBackupStore BackupStore { get; set; }

        /// <summary>
        /// Gets or sets how many month folders are read at once. Defaults to 1.
        /// </summary>
        public int MaxParallelFolders { get; set; } = 1;

        /// <summary>
        /// Gets or sets the logger of the run. Defaults to <see cref="NullLogger.Instance"/>.
        /// </summary>
        public ILogger Logger { get; set; } = NullLogger.Instance;

        /// <summary>
        /// Gets or sets what is told as each month folder is read; <c>null</c> for nothing. A progress that throws is ignored.
        /// </summary>
        public IProgress<CacheVerifyProgress> Progress { get; set; }

        /// <summary>
        /// Copies the options
        /// </summary>
        internal CacheVerifierOptions Clone()
        {
            return (CacheVerifierOptions)this.MemberwiseClone();
        }
    }
}
