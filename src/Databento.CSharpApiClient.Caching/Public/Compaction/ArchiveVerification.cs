namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// How a compaction checks a file it wrote before publishing it; a file that fails is deleted and its group left as it was
    /// </summary>
    public enum ArchiveVerification
    {
        /// <summary>
        /// The file is read back and every record compared, column by column, with its source read again; a DbnPack day copied as its
        /// blocks is compared byte by byte with its source's blocks instead, then decoded and its records counted
        /// </summary>
        EveryRecord,

        /// <summary>
        /// The file's index is read back and compared with the index written: the same days, each with the same record count. A DbnPack
        /// day copied as its blocks is not decoded, so a source block gone bad on disk is copied as it is.
        /// </summary>
        CountsOnly,

        /// <summary>
        /// The file is published as written
        /// </summary>
        None,
    }
}
