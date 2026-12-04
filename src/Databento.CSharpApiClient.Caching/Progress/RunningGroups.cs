using System;
using System.Collections.Generic;

namespace Databento.CSharpApiClient.Caching.Progress
{
    /// <summary>
    /// The groups of a run that are running, credited with the work they have probably done so far: the time each has run at the pace of the groups that finished,
    /// at most <see cref="MaxCreditedFraction"/> of it.
    /// Groups run at once each hold part of the run's work until they end, so a pace that counts only finished groups is short of the work in flight and its estimate runs long.
    /// A group just started is credited nothing, so a run of one group at a time is told as before.
    /// Not thread-safe: its caller holds its own lock.
    /// </summary>
    internal sealed class RunningGroups
    {
        /// <summary>
        /// The most of a running group's work it is credited, so a group that runs longer than the others is never counted done.
        /// </summary>
        public const double MaxCreditedFraction = 0.95;

        private readonly Dictionary<int, (long StartTicks, long Bytes)> running = new();

        private long finishedTicks;

        private long finishedBytes;

        private int finishedGroupCount;

        /// <summary>
        /// Starts a group
        /// </summary>
        /// <param name="groupNumber">The group's number in the run</param>
        /// <param name="elapsed">Time the run has spent so far</param>
        /// <param name="groupBytesToRead">The bytes the group is to read</param>
        public void Start(int groupNumber, TimeSpan elapsed, long groupBytesToRead)
        {
            this.running[groupNumber] = (elapsed.Ticks, groupBytesToRead);
        }

        /// <summary>
        /// Ends a group, its time and bytes counted in the pace of a group
        /// </summary>
        public void End(int groupNumber, TimeSpan elapsed, long groupBytesToRead)
        {
            if(this.running.Remove(groupNumber, out (long StartTicks, long Bytes) group))
            {
                this.finishedTicks += Math.Max(0, elapsed.Ticks - group.StartTicks);
                this.finishedBytes += groupBytesToRead;
                ++this.finishedGroupCount;
            }
        }

        /// <summary>
        /// Gets the bytes the running groups have probably read by now: the time each has run at the bytes a finished group read a tick
        /// </summary>
        public long CreditBytes(TimeSpan elapsed)
        {
            if(this.finishedTicks <= 0 || this.finishedBytes <= 0)
            {
                return 0;
            }

            double bytesPerTick = (double)this.finishedBytes / this.finishedTicks;
            double credit = 0;
            foreach((long startTicks, long groupBytesToRead) in this.running.Values)
            {
                credit += Math.Min(MaxCreditedFraction * groupBytesToRead, Math.Max(0, elapsed.Ticks - startTicks) * bytesPerTick);
            }

            return (long)credit;
        }

        /// <summary>
        /// Gets the groups the running ones probably amount to by now, in thousandths: the time each has run against a finished group's
        /// </summary>
        public long CreditThousandthsOfGroups(TimeSpan elapsed)
        {
            if(this.finishedGroupCount == 0 || this.finishedTicks <= 0)
            {
                return 0;
            }

            double ticksPerGroup = (double)this.finishedTicks / this.finishedGroupCount;
            double credit = 0;
            foreach((long startTicks, long _) in this.running.Values)
            {
                credit += Math.Min(MaxCreditedFraction, Math.Max(0, elapsed.Ticks - startTicks) / ticksPerGroup);
            }

            return (long)(credit * 1000);
        }
    }
}
