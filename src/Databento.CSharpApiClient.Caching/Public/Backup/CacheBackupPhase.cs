namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// The step a backup is in, told with its <see cref="CacheBackupProgress"/>.
    /// </summary>
    public enum CacheBackupPhase
    {
        /// <summary>
        /// The cache's files are written into the tar in the staging folder.
        /// </summary>
        WritingTar,

        /// <summary>
        /// The tar is read back and every file checked against its manifest.
        /// </summary>
        CheckingTar,

        /// <summary>
        /// The store takes the tar, through <see cref="IBackupStore.PutAsync"/>, which tells no progress of its own.
        /// </summary>
        Storing,
    }
}
