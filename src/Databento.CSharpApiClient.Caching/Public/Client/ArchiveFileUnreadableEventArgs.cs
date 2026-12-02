using System;
using System.ComponentModel;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// An archive file <see cref="CachedDatabentoClient"/> cannot read. Without its full file a group-month is served as not cached, so its
    /// days are downloaded again; without its delta, the days only the delta holds are, and the rest come from the full file. The file is
    /// left in place: restore the cache from a backup, or remove the file.
    /// </summary>
    public sealed class ArchiveFileUnreadableEventArgs : EventArgs
    {
        /// <summary>
        /// Initializes the event's data
        /// </summary>
        /// <param name="path">Full path of the file</param>
        /// <param name="exception">What reading it threw</param>
        public ArchiveFileUnreadableEventArgs(string path, Exception exception)
        {
            this.FilePath = path;
            this.Exception = exception;
        }

        /// <summary>
        /// Gets the full path of the file.
        /// </summary>
        public string FilePath { get; }

        /// <summary>
        /// Gets the same as <see cref="FilePath"/>, its name before 1.10.0.
        /// </summary>
        [Obsolete("Use FilePath. Path is removed in 2.0.0.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public string Path => this.FilePath;

        /// <summary>
        /// Gets what reading the file threw.
        /// </summary>
        public Exception Exception { get; }
    }
}
