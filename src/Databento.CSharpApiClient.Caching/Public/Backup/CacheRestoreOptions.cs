using System;
using System.ComponentModel;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// Settings of a <see cref="DatabentoCacheRestore"/>
    /// </summary>
    public sealed class CacheRestoreOptions
    {
        private ILogger logger = NullLogger.Instance;

        /// <summary>
        /// Gets or sets the cache root to restore; it need not exist.
        /// </summary>
        public string CacheRoot { get; set; }

        /// <summary>
        /// Gets or sets the store the backups are in.
        /// </summary>
        public IBackupStore Store { get; set; }

        /// <summary>
        /// Gets or sets the folder a backup is unpacked and checked in before it is moved into the cache, on the cache root's volume so
        /// each file moves by a rename; it neither holds nor is inside the cache root.
        /// </summary>
        public string StagingFolder { get; set; }

        /// <summary>
        /// Gets or sets what tells whether something is using the cache, such as a service holding a <see cref="CachedDatabentoClient"/> on
        /// it; <c>null</c> for no check. Whatever uses the cache must be stopped before a restore; on Windows the restore also refuses while an archive file is open, as a running client keeps them,
        /// but Linux shows no such thing.
        /// </summary>
        public ICacheInUseChecker InUseChecker { get; set; }

        /// <summary>
        /// Gets or sets what happens to the files the cache root holds: day files kept by default, or everything moved aside or deleted
        /// for a restore into a clean root.
        /// </summary>
        public ExistingCacheFiles ExistingFiles { get; set; } = ExistingCacheFiles.Keep;

        /// <summary>
        /// Gets or sets whether the restore only unpacks and checks the backup into <see cref="DryRunFolder"/> and changes nothing in the cache.
        /// </summary>
        public bool DryRun { get; set; }

        /// <summary>
        /// Gets or sets the folder a dry run unpacks into, under the backup's name; it neither holds nor is inside the cache root or the staging folder.
        /// </summary>
        public string DryRunFolder { get; set; }

        /// <summary>
        /// Gets or sets the clock of the time written into the restore's marker.
        /// </summary>
        internal TimeProvider Clock { get; set; } = TimeProvider.System;

        /// <summary>
        /// Gets or sets the same clock, the package's own tests' to set; leave it unset. Removed from the public API in 2.0.0.
        /// </summary>
        [Obsolete("TimeProvider is for this package's own tests; leave it unset. It is removed from the public API in 2.0.0.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public TimeProvider TimeProvider { get => this.Clock; set => this.Clock = value; }

        /// <summary>
        /// Gets or sets the logger the restore's steps are written to, with its refusals and failures. Default, and when set to <c>null</c>,
        /// <see cref="NullLogger.Instance"/>: nothing is logged.
        /// Its methods shall not throw; anything they throw is dropped, losing the line but never changing what is served or written.
        /// It may be called from several threads at once, so it must be thread-safe.
        /// </summary>
        public ILogger Logger
        {
            get => this.logger;
            set => this.logger = value ?? NullLogger.Instance;
        }

        /// <summary>
        /// Gets or sets what is told as each step of the restore starts and as it reads the backup: where it is and how long it should
        /// still take; <c>null</c>, the default, for nothing. It is told on the restore's thread, one report at a time. A handler that throws
        /// loses its report and changes nothing.
        /// </summary>
        public IProgress<CacheRestoreProgress> Progress { get; set; }
    }
}
