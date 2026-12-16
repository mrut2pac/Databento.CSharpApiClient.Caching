using System;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// A backup in a store, as <see cref="DatabentoCacheInfo"/> lists it
    /// </summary>
    public sealed class CacheBackupInfo
    {
        internal CacheBackupInfo(string name, DateTime? startUtc, long? tarBytes)
        {
            this.Name = name;
            this.StartUtc = startUtc;
            this.TarBytes = tarBytes;
        }

        /// <summary>
        /// Gets the backup's name in its store, its start, UTC, <c>yyyyMMddTHHmmss</c>.
        /// </summary>
        public string Name { get; }

        /// <summary>
        /// Gets when the backup started, read from its name, or <c>null</c> when the name is not of that form.
        /// </summary>
        public DateTime? StartUtc { get; }

        /// <summary>
        /// Gets the size of the backup's tar, its parts' together when it is split, in bytes, or <c>null</c> when its store cannot tell it without reading it.
        /// </summary>
        public long? TarBytes { get; }

        /// <summary>
        /// Gets the number of tars the backup is kept in: 1 unless <see cref="CacheBackupOptions.MaxTarBytes"/> split it, or <c>null</c> when its store could not tell.
        /// </summary>
        public int? PartCount { get; internal set; }
    }
}
