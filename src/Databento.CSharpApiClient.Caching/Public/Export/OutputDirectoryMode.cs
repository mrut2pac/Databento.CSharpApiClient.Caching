namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// Where in <see cref="CacheExportOptions.ParentDirectory"/> an export is written. Either way, an export deletes only files it can prove an
    /// export wrote, and a run stopped by a failure, a cancellation or a power cut leaves nothing that a later run does not clean up.
    /// </summary>
    public enum OutputDirectoryMode
    {
        /// <summary>
        /// Each run writes a new folder, <c>&lt;Label&gt;_&lt;start, UTC, yyyyMMddTHHmmss&gt;</c>, or the time alone without a label, a
        /// second later when the name is taken; nothing is ever overwritten.
        /// </summary>
        Timestamped = 0,

        /// <summary>
        /// Each run writes the same folder, <c>&lt;Directory&gt;\&lt;Label&gt;</c>, replacing the export there. <b>It deletes the folder's
        /// previous export first: point it at a folder used for nothing else, and read nothing from it while an export runs.</b> A folder
        /// that does not hold its previous export exactly as the manifest says, its SHA-256, its files' sizes and write times, and nothing
        /// else, stops the run before anything is deleted.
        /// </summary>
        Fixed = 1,
    }
}
