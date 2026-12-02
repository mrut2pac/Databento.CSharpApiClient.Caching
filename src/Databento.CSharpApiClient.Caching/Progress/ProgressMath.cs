using System;

namespace Databento.CSharpApiClient.Caching.Progress
{
    /// <summary>
    /// The percent and the estimate every run's progress reports, and its safe telling
    /// </summary>
    internal static class ProgressMath
    {
        /// <summary>
        /// Gets how much is done, 0 to 100; 0 when nothing is planned
        /// </summary>
        public static double Percent(long done, long planned)
        {
            return planned <= 0 ? 0 : Math.Min(100.0, 100.0 * done / planned);
        }

        /// <summary>
        /// Gets the time the rest should take at the pace so far; <c>null</c> until something is done, never negative
        /// </summary>
        public static TimeSpan? Remaining(TimeSpan elapsed, long done, long planned)
        {
            return done <= 0 ? null : TimeSpan.FromTicks((long)((double)elapsed.Ticks * Math.Max(0, planned - done) / done));
        }

        /// <summary>
        /// Tells the progress, if any is to be told; an exception it throws is ignored, since progress is only diagnostic and must not
        /// stop or change a run
        /// </summary>
        public static void ReportIgnoringErrors<T>(IProgress<T> progress, T report)
        {
            try
            {
                progress?.Report(report);
            }
            catch(Exception)
            {
                // a failing progress handler loses its report
            }
        }
    }
}
