using System;
using System.Threading;

namespace Databento.CSharpApiClient.Caching.Progress
{
    /// <summary>
    /// Counts the bytes a run step streams and tells when a report is due: each time the count crosses another thousandth of the bytes
    /// planned, or, with none planned, another <see cref="UnplannedStep"/> bytes, so a run of any size reports about a thousand times at
    /// most, never once per buffer. Safe for reads on several threads.
    /// </summary>
    internal sealed class ByteProgress
    {
        /// <summary>
        /// The bytes between reports when the step's size is not known
        /// </summary>
        public const long UnplannedStep = 16L * 1024 * 1024;

        private readonly long step;

        private readonly Action<long> due;

        private long done;

        private long nextReport;

        /// <param name="planned">The bytes the step should stream, or <c>null</c> when not known</param>
        /// <param name="due">What is told the bytes done so far when a report is due</param>
        public ByteProgress(long? planned, Action<long> due)
        {
            this.step = planned > 0 ? Math.Max(1, planned.Value / 1000) : UnplannedStep;
            this.nextReport = this.step;
            this.due = due;
        }

        /// <summary>
        /// Gets the bytes counted so far.
        /// </summary>
        public long Done => Interlocked.Read(ref this.done);

        /// <summary>
        /// Counts bytes streamed, telling a report when the count crosses the next step
        /// </summary>
        public void Add(int bytes)
        {
            long total = Interlocked.Add(ref this.done, bytes);
            long next = Interlocked.Read(ref this.nextReport);
            if(total >= next && Interlocked.CompareExchange(ref this.nextReport, (total / this.step + 1) * this.step, next) == next)
            {
                this.due(total);
            }
        }
    }
}
