namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// The step a restore is in, told with its <see cref="CacheRestoreProgress"/>.
    /// </summary>
    public enum CacheRestorePhase
    {
        /// <summary>
        /// The backup's tar is read from the store, every file checked against its manifest and written into the staging folder, or the
        /// dry run's folder.
        /// </summary>
        ReadingBackup,

        /// <summary>
        /// The checked files are moved into the cache root, after its files are cleared as <see cref="CacheRestoreOptions.ExistingFiles"/>
        /// says. A dry run has no such step.
        /// </summary>
        SwappingIn,
    }
}
