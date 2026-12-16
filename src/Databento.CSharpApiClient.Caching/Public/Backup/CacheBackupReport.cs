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
        /// Gets the number of older backups deleted by <see cref="CacheBackupOptions.Retention"/>.
        /// </summary>
        public int OldBackupsDeleted { get; }

        /// <summary>
        /// Gets the number of tars the backup was put into the store as: 1 unless <see cref="CacheBackupOptions.MaxTarBytes"/> split it into parts.
        /// </summary>
        public int PartCount { get; internal set; } = 1;

        /// <summary>
        /// Gets the staging folder this run created and could not delete, as files were left in it, or <c>null</c> when it left none; the run logs it as a warning too.
        /// </summary>
        public LeftFolder StagingFolderLeft { get; internal set; }
    }
}
