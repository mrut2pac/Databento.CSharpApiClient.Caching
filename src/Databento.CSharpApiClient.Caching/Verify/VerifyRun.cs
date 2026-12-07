using System;

namespace Databento.CSharpApiClient.Caching.Verify
{
    /// <summary>
    /// What the month folders of one verify run share: its settings, the cache's day cutoff, and the report they add to
    /// </summary>
    internal sealed class VerifyRun
    {
        public VerifyRun(CacheVerifierOptions options, string cutoff, CacheVerifyReport report)
        {
            this.Options = options;
            this.Cutoff = cutoff;
            this.Report = report;
        }

        /// <summary>
        /// Gets the run's settings, as the verifier copied them.
        /// </summary>
        public CacheVerifierOptions Options { get; }

        /// <summary>
        /// Gets the cache's day cutoff, which its file names carry.
        /// </summary>
        public string Cutoff { get; }

        /// <summary>
        /// Gets the report the run adds to.
        /// </summary>
        public CacheVerifyReport Report { get; }

        /// <summary>
        /// Tells whether a UTC day is in the run's range
        /// </summary>
        public bool IsInRange(DateTime day)
        {
            DateOnly date = DateOnly.FromDateTime(day);
            return (!this.Options.FirstDay.HasValue || date >= this.Options.FirstDay.Value) && (!this.Options.LastDay.HasValue || date <= this.Options.LastDay.Value);
        }

        /// <summary>
        /// Tells whether a month holds a day in the run's range
        /// </summary>
        public bool IsMonthInRange(DateTime month)
        {
            DateOnly first = new(month.Year, month.Month, 1);
            DateOnly last = first.AddMonths(1).AddDays(-1);
            return (!this.Options.FirstDay.HasValue || last >= this.Options.FirstDay.Value) && (!this.Options.LastDay.HasValue || first <= this.Options.LastDay.Value);
        }
    }
}
