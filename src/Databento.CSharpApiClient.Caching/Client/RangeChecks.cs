using System;
using System.Collections.Generic;
using System.Linq;

namespace Databento.CSharpApiClient.Caching.Client
{
    /// <summary>
    /// The checks of a time-series call's or a batch job's symbols and range that both make
    /// </summary>
    internal static class RangeChecks
    {
        private const string AllSymbols = "ALL_SYMBOLS";

        /// <summary>
        /// Refuses no symbols, an empty one, or <c>ALL_SYMBOLS</c>, which the cache cannot file by symbol
        /// </summary>
        /// <exception cref="ArgumentException">The symbols cannot be cached</exception>
        public static void ThrowIfSymbolsCannotBeCached(IReadOnlyList<string> symbols)
        {
            if(symbols.Count == 0 || symbols.Any(string.IsNullOrEmpty))
            {
                throw new ArgumentException("At least one symbol is needed, and none may be empty.", nameof(symbols));
            }

            if(symbols.Contains(AllSymbols, StringComparer.Ordinal))
            {
                throw new ArgumentException("ALL_SYMBOLS cannot be cached: ask for the raw symbols.", nameof(symbols));
            }
        }

        /// <summary>
        /// Refuses a range that ends at or before it starts
        /// </summary>
        /// <exception cref="ArgumentException">The range is empty</exception>
        public static void ThrowIfEmpty(DateTimeOffset startUtc, DateTimeOffset endUtc)
        {
            if(endUtc <= startUtc)
            {
                throw new ArgumentException(Invariant($"The range ends ({endUtc:O}) at or before it starts ({startUtc:O})."), nameof(endUtc));
            }
        }
    }
}
