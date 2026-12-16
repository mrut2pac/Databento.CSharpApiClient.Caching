namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// The step a backup is in, told with its <see cref="CacheBackupProgress"/>.
    /// </summary>
    public enum CacheBackupPhase
    {
        /// <summary>
        /// The cache's files are written into the tar in the staging folder, or into each part of a split backup in turn.
        /// </summary>
        WritingTar,

        /// <summary>
        /// The tar, or each part, is read back and every file checked against its manifest.
        /// </summary>
        CheckingTar,

        /// <summary>
        /// The store takes the tar, or every part of a split backup, through
        /// <see cref="IBackupStore.PutAsync(string, System.Collections.Generic.IReadOnlyList{BackupPart}, System.Threading.CancellationToken)"/>, which tells no progress of its own.
        /// </summary>
        Storing,
    }
}
