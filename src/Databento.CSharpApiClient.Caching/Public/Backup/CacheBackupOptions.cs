using System;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// Settings of a <see cref="DatabentoCacheBackup"/>
    /// </summary>
    public sealed class CacheBackupOptions
    {
        private ILogger logger = NullLogger.Instance;

        /// <summary>
        /// Gets or sets the cache root to back up, which holds <c>metadata.json</c> and one folder per Databento dataset.
        /// </summary>
        public string CacheRoot { get; set; }

        /// <summary>
        /// Gets or sets the store the backups go into.
        /// </summary>
        public IBackupStore Store { get; set; }

        /// <summary>
        /// Gets or sets the folder a backup's tar is written and checked in before it goes into the store, with room for the whole cache; it neither holds nor is inside the cache root.
        /// A folder the run creates is deleted again once the run leaves it empty; one that was there before is kept.
        /// </summary>
        public string StagingFolder { get; set; }

        /// <summary>
        /// Gets or sets which backups are kept once a new one is in the store; the newest 5 by default.
        /// </summary>
        public BackupRetention Retention { get; set; } = BackupRetention.KeepLast(5);

        /// <summary>
        /// Gets or sets the most day files a cache may hold and still be backed up unforced; 0 or more. A cache past it is compacted first, since each day file is a tar entry of its own.
        /// </summary>
        public int MaxBackupDayFiles { get; set; } = 10_000;

        /// <summary>
        /// Gets or sets the most bytes one tar of a backup may take, for a store or file system that caps a file's size; 0, the default, for no limit, which writes the backup as one tar.
        /// A backup past it is split into parts, each a tar with its own manifest, and a file is never split across parts: a cache holding a file too large for a part of its own is refused.
        /// The store must keep parts, as <see cref="LocalDirectoryBackupStore"/> does.
        /// </summary>
        public long MaxTarBytes { get; set; }

        /// <summary>
        /// Gets or sets the clock that names each backup by its start.
        /// </summary>
        internal TimeProvider Clock { get; set; } = TimeProvider.System;

        /// <summary>
        /// Gets or sets the logger the backup's steps are written to, with its refusals and failures. Default, and when set to <c>null</c>, <see cref="NullLogger.Instance"/>: nothing is logged.
        /// Its methods shall not throw; anything they throw is dropped, losing the line but never changing what is served or written. It may be called from several threads at once,
        /// so it must be thread-safe.
        /// </summary>
        public ILogger Logger
        {
            get => this.logger;
            set => this.logger = value ?? NullLogger.Instance;
        }

        /// <summary>
        /// Gets or sets what is told as each step of the backup starts and as it streams the cache and its tar: where it is and how long it should still take; <c>null</c>, the default, for nothing.
        /// It is told on the backup's thread, one report at a time. A handler that throws loses its report and changes nothing.
        /// </summary>
        public IProgress<CacheBackupProgress> Progress { get; set; }

        /// <summary>
        /// Copies the options
        /// </summary>
        internal CacheBackupOptions Clone()
        {
            return (CacheBackupOptions)this.MemberwiseClone();
        }
    }
}
