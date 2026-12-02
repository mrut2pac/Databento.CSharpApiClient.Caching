using System;
using System.Threading;

namespace Databento.CSharpApiClient.Caching.Progress
{
    /// <summary>
    /// Counts the bytes a run step streams and tells when a report is due: each time the count crosses another thousandth of the bytes
    /// planned, or, with none planned, another <see cref="UnplannedReportStepBytes"/> bytes, so a run of any size reports about a thousand times at
    /// most, never once per buffer. Safe for reads on several threads.
    /// </summary>
    internal sealed class ByteProgress
    {
        /// <summary>
        /// The bytes between reports when the step's size is not known
        /// </summary>
        public const long UnplannedReportStepBytes = 16L * 1024 * 1024;

        private readonly long reportStepBytes;

        private readonly Action<long> onReportDue;

        private long bytesDone;

        private long nextReportAtBytes;

        /// <param name="plannedBytes">The bytes the step should stream, or <c>null</c> when not known</param>
        /// <param name="onReportDue">What is told the bytes done so far when a report is due</param>
        public ByteProgress(long? plannedBytes, Action<long> onReportDue)
        {
            this.reportStepBytes = plannedBytes > 0 ? Math.Max(1, plannedBytes.Value / 1000) : UnplannedReportStepBytes;
            this.nextReportAtBytes = this.reportStepBytes;
            this.onReportDue = onReportDue;
        }

        /// <summary>
        /// Gets the bytes counted so far.
        /// </summary>
        public long BytesDone => Interlocked.Read(ref this.bytesDone);

        /// <summary>
        /// Counts bytes streamed, telling a report when the count crosses the next step
        /// </summary>
        public void Add(int bytesStreamed)
        {
            long total = Interlocked.Add(ref this.bytesDone, bytesStreamed);
            long next = Interlocked.Read(ref this.nextReportAtBytes);
            if(total >= next && Interlocked.CompareExchange(ref this.nextReportAtBytes, (total / this.reportStepBytes + 1) * this.reportStepBytes, next) == next)
            {
                this.onReportDue(total);
            }
        }
    }
}
