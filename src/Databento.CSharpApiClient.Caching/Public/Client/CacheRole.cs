namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// What a <see cref="CachedDatabentoClient"/> may do to its cache: a cache has one owner, the process that downloads into it, and may
    /// have readers and offline clients beside it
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
        /// <see cref="CacheMode.Bypass"/> call and the calls that save days throw. Needs an API key, which serves only Databento's metadata
        /// and symbology calls. Takes no lock, so it opens beside the owner and other readers.
        /// </summary>
        Reader = 1,

        /// <summary>
        /// Reads as a <see cref="Reader"/> does, but makes no call to Databento at all, for a machine with no key or no connection: it needs
        /// no API key, ignores one given, and Databento's metadata and symbology calls throw <see cref="System.InvalidOperationException"/>.
        /// </summary>
        Offline = 2,
    }
}
