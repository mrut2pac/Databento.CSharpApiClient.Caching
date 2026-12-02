using System;
using System.ComponentModel;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// What a <see cref="DatabentoCacheBackup"/> put into the store
    /// </summary>
    public sealed class CacheBackupReport
    {
        internal CacheBackupReport(string name, int fileCount, long totalBytes, int dayFileCount, int oldBackupsDeleted)
        {
            this.Name = name;
            this.FileCount = fileCount;
            this.TotalBytes = totalBytes;
            this.DayFileCount = dayFileCount;
            this.OldBackupsDeleted = oldBackupsDeleted;
        }

        /// <summary>
        /// Gets the backup's name in the store: its start, UTC, <c>yyyyMMddTHHmmss</c>.
        /// </summary>
        public string Name { get; }

        /// <summary>
        /// Gets the number of files the backup holds.
        /// </summary>
        public int FileCount { get; }

        /// <summary>
        /// Gets the bytes of the backup's files together.
        /// </summary>
        public long TotalBytes { get; }

        /// <summary>
        /// Gets the number of day files the cache held when the backup started; with the backup unforced, at most <see cref="CacheBackupOptions.MaxBackupDayFiles"/>.
        /// </summary>
        public int DayFileCount { get; }

        /// <summary>
        /// Gets the same as <see cref="DayFileCount"/>, its name before 1.10.0.
        /// </summary>
        [Obsolete("Use DayFileCount. DayFiles is removed in 2.0.0.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public int DayFiles => this.DayFileCount;

        /// <summary>
        /// Gets the number of older backups deleted by <see cref="CacheBackupOptions.Retention"/>.
        /// </summary>
        public int OldBackupsDeleted { get; }
    }
}
