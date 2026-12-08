namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// A folder a run created and could not delete, as files were left in it, such as a staged tar another program still held: where it is, and how many files and bytes are in it,
    /// for its user to delete once nothing uses them
    /// </summary>
    public sealed class LeftFolder
    {
        internal LeftFolder(string path, int fileCount, long totalBytes)
        {
            this.Path = path;
            this.FileCount = fileCount;
            this.TotalBytes = totalBytes;
        }

        /// <summary>
        /// Gets the folder's full path.
        /// </summary>
        public string Path { get; }

        /// <summary>
        /// Gets the number of files in it, those of its subfolders included, as far as they could be listed.
        /// </summary>
        public int FileCount { get; }

        /// <summary>
        /// Gets the bytes of those files.
        /// </summary>
        public long TotalBytes { get; }
    }
}
