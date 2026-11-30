using System;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// Where an <see cref="ICachedDatabentoClient.EnsureCachedAsync(string, string, System.Collections.Generic.IReadOnlyList{string}, DateTimeOffset, DateTimeOffset, IProgress{EnsureCachedProgress}, System.Threading.CancellationToken)"/>
    /// call is, told once the cache is searched and again as each download's symbol-days are saved. <see cref="PercentDone"/> and
    /// <see cref="EstimatedRemaining"/> go by the symbol-days to download, as the cached ones cost no time.
    /// </summary>
    public sealed class EnsureCachedProgress
    {
        internal EnsureCachedProgress(int symbolDays, int foundCached, int toDownload, int symbolDaysDone, TimeSpan elapsed, TimeSpan downloading)
        {
            this.SymbolDays = symbolDays;
            this.FoundCached = foundCached;
            this.ToDownload = toDownload;
            this.SymbolDaysDone = symbolDaysDone;
            this.PercentDone = toDownload <= 0 ? 100 : Math.Min(100, 100.0 * symbolDaysDone / toDownload);
            this.Elapsed = elapsed;
            if(symbolDaysDone > 0)
            {
                this.EstimatedRemaining = TimeSpan.FromTicks((long)((double)downloading.Ticks * Math.Max(0, toDownload - symbolDaysDone) / symbolDaysDone));
            }
        }

        /// <summary>
        /// Gets the symbol-days the call asked for: each symbol on each UTC day of the range.
        /// </summary>
        public int SymbolDays { get; }

        /// <summary>
        /// Gets the symbol-days the cache already held, found by day file name and the archive's index.
        /// </summary>
        public int FoundCached { get; }

        /// <summary>
        /// Gets the symbol-days the call downloads: those the cache did not hold.
        /// </summary>
        public int ToDownload { get; }

        /// <summary>
        /// Gets the symbol-days downloaded so far, saved or not (a day too recent, past the available end or empty and not listed is
        /// downloaded but not saved), with those another call was downloading and saved meanwhile.
        /// </summary>
        public int SymbolDaysDone { get; }

        /// <summary>
        /// Gets how much of the download is done, from 0 to 100: <see cref="SymbolDaysDone"/> against <see cref="ToDownload"/>; 100 when
        /// nothing is to download.
        /// </summary>
        public double PercentDone { get; }

        /// <summary>
        /// Gets the time the call has spent so far, its search of the cache included.
        /// </summary>
        public TimeSpan Elapsed { get; }

        /// <summary>
        /// Gets the time the downloads should still take, by their pace so far; <c>null</c> until a symbol-day is done.
        /// </summary>
        public TimeSpan? EstimatedRemaining { get; }
    }
}
