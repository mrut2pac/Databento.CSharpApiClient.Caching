namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// What a <see cref="CachedDatabentoClient"/> may do to its cache: a cache has one owner, the process that downloads into it, and may
    /// have readers beside it
    /// </summary>
    public enum CacheRole
    {
        /// <summary>
        /// Downloads and saves what the cache lacks, and holds <c>owner.lock</c> in the cache root while it lives, so a second owner of the
        /// root fails when it opens.
        /// </summary>
        Owner = 0,

        /// <summary>
        /// Serves what the cache holds and writes nothing to it: every call reads as <see cref="CacheMode.CacheOnly"/> does, a
        /// <see cref="CacheMode.Bypass"/> call and the calls that save days throw, and no API key is needed but for Databento's metadata
        /// and symbology calls. Takes no lock, so it opens beside the owner and other readers.
        /// </summary>
        Reader = 1,
    }
}
