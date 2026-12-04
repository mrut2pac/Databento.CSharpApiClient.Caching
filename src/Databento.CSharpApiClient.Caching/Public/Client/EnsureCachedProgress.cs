using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// Where an <see cref="ICachedDatabentoClient.EnsureCachedAsync(string, string, IReadOnlyList{string}, DateTimeOffset, DateTimeOffset, IProgress{EnsureCachedProgress}, CancellationToken)"/>
    /// call is, told once the cache is searched and again as each download's symbol-days are saved. <see cref="PercentDone"/> and
    /// <see cref="EstimatedRemaining"/> go by the symbol-days to download, as the cached ones cost no time.
    /// </summary>
    public sealed class EnsureCachedProgress
    {
        internal EnsureCachedProgress(int symbolDayCount, int foundCachedCount, int toDownloadCount, int symbolDaysDone, TimeSpan elapsed, TimeSpan? estimatedRemaining)
        {
            this.SymbolDayCount = symbolDayCount;
            this.FoundCachedCount = foundCachedCount;
            this.ToDownloadCount = toDownloadCount;
            this.SymbolDaysDone = symbolDaysDone;
            this.PercentDone = toDownloadCount <= 0 ? 100 : Math.Min(100, 100.0 * symbolDaysDone / toDownloadCount);
            this.Elapsed = elapsed;
            this.EstimatedRemaining = estimatedRemaining;
        }

        /// <summary>
        /// Gets the symbol-days the call asked for: each symbol on each UTC day of the range.
        /// </summary>
        public int SymbolDayCount { get; }

        /// <summary>
        /// Gets the same as <see cref="SymbolDayCount"/>, its name before 1.10.0.
        /// </summary>
        [Obsolete("Use SymbolDayCount. SymbolDays is removed in 2.0.0.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public int SymbolDays => this.SymbolDayCount;

        /// <summary>
        /// Gets the symbol-days the cache already held, found by day file name and the archive's index.
        /// </summary>
        public int FoundCachedCount { get; }

        /// <summary>
        /// Gets the same as <see cref="FoundCachedCount"/>, its name before 1.10.0.
        /// </summary>
        [Obsolete("Use FoundCachedCount. FoundCached is removed in 2.0.0.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public int FoundCached => this.FoundCachedCount;

        /// <summary>
        /// Gets the symbol-days the call downloads: those the cache did not hold.
        /// </summary>
        public int ToDownloadCount { get; }

        /// <summary>
        /// Gets the same as <see cref="ToDownloadCount"/>, its name before 1.10.0.
        /// </summary>
        [Obsolete("Use ToDownloadCount. ToDownload is removed in 2.0.0.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public int ToDownload => this.ToDownloadCount;

        /// <summary>
        /// Gets the symbol-days downloaded so far, saved or not (a day too recent, past the available end or empty and not listed is
        /// downloaded but not saved), with those another call was downloading and saved meanwhile.
        /// </summary>
        public int SymbolDaysDone { get; }

        /// <summary>
        /// Gets how much of the download is done, from 0 to 100: <see cref="SymbolDaysDone"/> against <see cref="ToDownloadCount"/>; 100 when
        /// nothing is to download.
        /// </summary>
        public double PercentDone { get; }

        /// <summary>
        /// Gets the time the call has spent so far, its search of the cache included.
        /// </summary>
        public TimeSpan Elapsed { get; }

        /// <summary>
        /// Gets the time the downloads should still take, by their recent pace (their last 200 downloads, or since the start until then); <c>null</c> until a symbol-day is done.
        /// </summary>
        public TimeSpan? EstimatedRemaining { get; }
    }
}
