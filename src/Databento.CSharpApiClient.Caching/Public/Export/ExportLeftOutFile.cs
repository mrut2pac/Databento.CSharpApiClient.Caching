using System;
using System.ComponentModel;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// A file an export left out, whole, because a cache file it reads from was gone, changed since the export started, or unreadable;
    /// running the export again writes it
    /// </summary>
    public sealed class ExportLeftOutFile
    {
        internal ExportLeftOutFile(string path, string reason)
        {
            this.RelativePath = path;
            this.Reason = reason;
        }

        /// <summary>
        /// Gets the file's path under the export's folder, as it would have been written.
        /// </summary>
        public string RelativePath { get; }

        /// <summary>
        /// Gets the same as <see cref="RelativePath"/>, its name before 1.10.0.
        /// </summary>
        [Obsolete("Use RelativePath. Path is removed in 2.0.0.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public string Path => this.RelativePath;

        /// <summary>
        /// Gets why it was left out.
        /// </summary>
        public string Reason { get; }
    }
}
