using System;
using System.IO;

namespace Databento.CSharpApiClient.Caching.Export
{
    /// <summary>
    /// A cache file as an export's snapshot listed it: its path, length and last write time, so a read can tell it is still that file
    /// </summary>
    internal readonly record struct ListedFile(string FilePath, long Length, DateTime LastWriteUtc)
    {
        /// <summary>
        /// Lists a file as it is now
        /// </summary>
        public static ListedFile Of(FileInfo cacheFile)
        {
            return new ListedFile(cacheFile.FullName, cacheFile.Length, cacheFile.LastWriteTimeUtc);
        }

        /// <summary>
        /// Gets whether the file is still there, with the length and last write time it was listed with
        /// </summary>
        public bool IsUnchanged()
        {
            FileInfo currentFile = new(this.FilePath);
            return currentFile.Exists && currentFile.Length == this.Length && currentFile.LastWriteTimeUtc == this.LastWriteUtc;
        }
    }
}
