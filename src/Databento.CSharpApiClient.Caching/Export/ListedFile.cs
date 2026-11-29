using System;
using System.IO;

namespace Databento.CSharpApiClient.Caching.Export
{
    /// <summary>
    /// A cache file as an export's snapshot listed it: its path, length and last write time, so a read can tell it is still that file
    /// </summary>
    internal readonly record struct ListedFile(string Path, long Length, DateTime LastWriteUtc)
    {
        /// <summary>
        /// Lists a file as it is now
        /// </summary>
        public static ListedFile Of(FileInfo file)
        {
            return new ListedFile(file.FullName, file.Length, file.LastWriteTimeUtc);
        }

        /// <summary>
        /// Gets whether the file is still there, with the length and last write time it was listed with
        /// </summary>
        public bool IsUnchanged()
        {
            FileInfo file = new(this.Path);
            return file.Exists && file.Length == this.Length && file.LastWriteTimeUtc == this.LastWriteUtc;
        }
    }
}
