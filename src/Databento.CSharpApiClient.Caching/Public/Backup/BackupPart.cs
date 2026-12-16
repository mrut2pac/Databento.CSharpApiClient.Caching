using System;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// One tar of a backup, as <see cref="IBackupStore.PutAsync(string, System.Collections.Generic.IReadOnlyList{BackupPart}, System.Threading.CancellationToken)"/> takes it:
    /// the finished, checked tar in the staging folder and its SHA-256. A backup is one part unless <see cref="CacheBackupOptions.MaxTarBytes"/> splits it.
    /// </summary>
    public sealed class BackupPart
    {
        /// <summary>
        /// Creates a part
        /// </summary>
        /// <param name="tarPath">The finished, checked tar in the staging folder</param>
        /// <param name="sha256">The tar's SHA-256, lowercase hex</param>
        /// <exception cref="ArgumentException"><paramref name="tarPath"/> or <paramref name="sha256"/> is <c>null</c> or empty</exception>
        public BackupPart(string tarPath, string sha256)
        {
            ArgumentException.ThrowIfNullOrEmpty(tarPath);
            ArgumentException.ThrowIfNullOrEmpty(sha256);
            this.TarPath = tarPath;
            this.Sha256 = sha256;
        }

        /// <summary>
        /// Gets the tar in the staging folder; the store may move it, so it may be gone from there once the put returns.
        /// </summary>
        public string TarPath { get; }

        /// <summary>
        /// Gets the tar's SHA-256, lowercase hex.
        /// </summary>
        public string Sha256 { get; }
    }
}
