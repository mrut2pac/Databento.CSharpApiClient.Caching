namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// A file a <see cref="DatabentoCacheVerifier"/> run could not read, or found not to hold what it should
    /// </summary>
    public sealed class CacheVerifyFailure
    {
        internal CacheVerifyFailure(CacheVerifyFileKind fileKind, string relativePath, string error)
        {
            this.FileKind = fileKind;
            this.RelativePath = relativePath;
            this.Error = error;
        }

        /// <summary>
        /// Gets what kind of file failed.
        /// </summary>
        public CacheVerifyFileKind FileKind { get; }

        /// <summary>
        /// Gets the file: its path under the cache root, or a backup's name in its store.
        /// </summary>
        public string RelativePath { get; }

        /// <summary>
        /// Gets why it failed. An archive file with several bad days fails once for each of them, each naming its symbol-day.
        /// </summary>
        public string Error { get; }
    }
}
