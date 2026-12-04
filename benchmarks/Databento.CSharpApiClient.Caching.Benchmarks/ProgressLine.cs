using System;
using System.Threading;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// Prints a step's progress line: done of planned, rate, time left and memory
    /// </summary>
    internal static class ProgressLine
    {
        public static void Report(string step, long done, long planned, ResourceSampler sampler)
        {
            double seconds = sampler.Elapsed.TotalSeconds;
            double rate = done / Math.Max(0.001, seconds);
            TimeSpan left = rate > 0 ? TimeSpan.FromSeconds((planned - done) / rate) : TimeSpan.Zero;
            Console.WriteLine(Invariant($"{DateTime.Now:HH:mm:ss} {step}: {done:N0} of {planned:N0} ({100.0 * done / Math.Max(1, planned):N1}%), {rate:N0}/s, about {left:hh\\:mm\\:ss} left,")
                + Invariant($" {sampler.CurrentWorkingSetBytes() / 1024.0 / 1024.0:N0} MB working set, {sampler.CurrentPrivateBytes() / 1024.0 / 1024.0:N0} MB committed"));
        }

        /// <summary>
        /// Prints where a package run is, by the percent and the estimate it reports itself
        /// </summary>
        /// <param name="step">The benchmark step</param>
        /// <param name="percentDone">The run's percent, or <c>null</c> when it does not know it</param>
        /// <param name="remaining">The run's estimate of the time left, or <c>null</c> before it has one</param>
        /// <param name="detail">What the run is doing, e.g. the group and the bytes</param>
        /// <param name="sampler">The step's resource sampler</param>
        public static void Report(string step, double? percentDone, TimeSpan? remaining, string detail, ResourceSampler sampler)
        {
            string percent = percentDone.HasValue ? Invariant($"{percentDone.Value:N1}%") : "?%";
            string left = remaining.HasValue ? Invariant($"about {remaining.Value:hh\\:mm\\:ss} left") : "estimating";
            Console.WriteLine(Invariant($"{DateTime.Now:HH:mm:ss} {step}: {percent} ({detail}), {left}, {sampler.CurrentWorkingSetBytes() / 1024.0 / 1024.0:N0} MB working set,")
                + Invariant($" {sampler.CurrentPrivateBytes() / 1024.0 / 1024.0:N0} MB committed"));
        }
    }

    /// <summary>
    /// Keeps a package run's latest progress report, told on the run's threads, and prints it every 10 seconds, so a long step shows where
    /// it is without a line per report
    /// </summary>
    /// <typeparam name="T">The run's progress report</typeparam>
    internal sealed class ProgressWatch<T> : IProgress<T>, IDisposable
        where T : class
    {
        private readonly Timer timer;

        private T last;

        /// <param name="print">Prints a report</param>
        public ProgressWatch(Action<T> print)
        {
            this.timer = new Timer(
                _ =>
                {
                    T seen = Volatile.Read(ref this.last);
                    if(seen != null)
                    {
                        print(seen);
                    }
                },
                null,
                TimeSpan.FromSeconds(10),
                TimeSpan.FromSeconds(10));
        }

        /// <summary>
        /// Keeps the report, on the caller's thread, unlike <see cref="Progress{T}"/>, which posts to the thread pool
        /// </summary>
        public void Report(T value)
        {
            Volatile.Write(ref this.last, value);
        }

        public void Dispose()
        {
            this.timer.Dispose();
        }
    }
}
