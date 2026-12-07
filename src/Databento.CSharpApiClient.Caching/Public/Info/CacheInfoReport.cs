using System;
using System.Collections.Generic;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// What a cache holds and what state it is in, as <see cref="DatabentoCacheInfo"/> read it
    /// </summary>
    public sealed class CacheInfoReport
    {
        internal CacheInfoReport(string cacheRoot)
        {
            this.CacheRoot = cacheRoot;
        }

        /// <summary>
        /// Gets the cache's root folder.
        /// </summary>
        public string CacheRoot { get; }

        /// <summary>
        /// Gets whether the root holds a cache's <c>metadata.json</c>; an empty root, or one only a client has opened, holds none.
        /// </summary>
        public bool HasMetadata { get; internal set; }

        /// <summary>
        /// Gets why <c>metadata.json</c> is not one this version accepts, as of a newer version, or <c>null</c> when it is or there is none; the schemas are then not listed.
        /// </summary>
        public string MetadataError { get; internal set; }

        /// <summary>
        /// Gets the format version of the cache's files, or <c>null</c> without metadata.
        /// </summary>
        public int? FormatVersion { get; internal set; }

        /// <summary>
        /// Gets the day cutoff of the cache's files, e.g. <c>UTC</c>, or <c>null</c> without metadata.
        /// </summary>
        public string DayCutoff { get; internal set; }

        /// <summary>
        /// Gets the archive format compaction writes, or <c>null</c> without metadata.
        /// </summary>
        public ArchiveFormat? ArchiveFormat { get; internal set; }

        /// <summary>
        /// Gets whether a restore of the cache is in progress, or was stopped before it finished. While one is, nothing that reads or writes the cache starts.
        /// </summary>
        public bool IsRestoreInProgress => this.RestoreMarkerText != null;

        /// <summary>
        /// Gets what the restore in progress wrote into its marker file, the backup and when it started, or <c>null</c> when no restore is in progress.
        /// </summary>
        public string RestoreMarkerText { get; internal set; }

        /// <summary>
        /// Gets whether the root holds <c>owner.lock</c>. On Windows the file exists only while an owner client has it open; on Linux one may outlive a process that was killed.
        /// </summary>
        public bool OwnerLockFileExists { get; internal set; }

        /// <summary>
        /// Gets whether the root holds <c>cache.lock</c>, which a compaction, backup, restore, unpack or verify holds while it runs; on Linux one may outlive a process that was killed.
        /// </summary>
        public bool CacheLockFileExists { get; internal set; }

        /// <summary>
        /// Gets each dataset's schemas, in dataset and schema order.
        /// </summary>
        public IReadOnlyList<CacheSchemaInfo> Schemas { get; internal set; } = Array.Empty<CacheSchemaInfo>();

        /// <summary>
        /// Gets the backups in the store given, oldest first, or <c>null</c> when no store was given.
        /// </summary>
        public IReadOnlyList<CacheBackupInfo> Backups { get; internal set; }
    }
}
