namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// The kind of a file a <see cref="DatabentoCacheVerifier"/> run reads
    /// </summary>
    public enum CacheVerifyFileKind
    {
        /// <summary>
        /// A DBN day file of one symbol-day, <c>.dbn.zst</c>.
        /// </summary>
        DayFile = 0,

        /// <summary>
        /// An archive file of a group-month, full file or delta, in either archive format.
        /// </summary>
        ArchiveFile = 1,

        /// <summary>
        /// A backup in the store the run was given.
        /// </summary>
        Backup = 2,
    }
}
