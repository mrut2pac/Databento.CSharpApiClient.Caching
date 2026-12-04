using System;

namespace Databento.CSharpApiClient.Caching.Client
{
    /// <summary>
    /// What a <see cref="CacheRole.Reader"/> or <see cref="CacheRole.Offline"/> client refuses: the calls that download or save days,
    /// which only the cache's owner makes
    /// </summary>
    internal static class NonOwnerRefusals
    {
        /// <summary>
        /// Gets the cache mode a time-series call reads with: its own for an owner; for a reader <see cref="CacheMode.CacheOnly"/>, which
        /// downloads nothing, so a day the cache lacks throws <see cref="NotCachedException"/>
        /// </summary>
        /// <exception cref="InvalidOperationException">A reader is asked to bypass the cache</exception>
        public static CacheMode GetReadMode(CachedDatabentoClientOptions options, CacheMode cacheMode)
        {
            if(options.Role == CacheRole.Owner)
            {
                return cacheMode;
            }

            if(cacheMode == CacheMode.Bypass)
            {
                throw new InvalidOperationException(Invariant($"{nameof(CacheMode)}.{nameof(CacheMode.Bypass)} downloads every symbol-day again, ")
                    + Invariant($"and this cached client opens {options.CacheRoot} as {options.Role}, which downloads nothing; ")
                    + Invariant($"read with {nameof(CacheMode.Use)} or {nameof(CacheMode.CacheOnly)}, or ask the cache's owner."));
            }

            return CacheMode.CacheOnly;
        }

        /// <summary>
        /// Refuses a call that saves days when the client is not the cache's owner
        /// </summary>
        /// <param name="options">The client's settings</param>
        /// <param name="call">The call, as the message names it</param>
        /// <exception cref="InvalidOperationException">The client is not the cache's owner</exception>
        public static void ThrowIfNotOwner(CachedDatabentoClientOptions options, string call)
        {
            if(options.Role != CacheRole.Owner)
            {
                throw new InvalidOperationException(Invariant($"{call} saves days into {options.CacheRoot}, and this cached client opens it as {options.Role}; only the cache's owner saves into it, ")
                    + Invariant($"so nothing was asked or saved."));
            }
        }
    }
}
