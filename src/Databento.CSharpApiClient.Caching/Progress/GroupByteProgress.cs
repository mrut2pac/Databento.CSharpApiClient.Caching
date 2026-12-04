using System;

namespace Databento.CSharpApiClient.Caching.Progress
{
    /// <summary>
    /// Tells how far a run of groups is, by the bytes of the groups finished against those planned, or by the groups finished when no
    /// bytes were planned or the run outgrew them. Safe for groups run at once.
    /// </summary>
    internal sealed class GroupByteProgress
    {
        private readonly object updateLock = new();

        private readonly int plannedGroups;

        private readonly long plannedBytes;

        private int groupsStarted;

        private int groupsFinished;

        private long bytesDone;

        private readonly PaceWindow bytesPace = new();

        private readonly PaceWindow groupsPace = new();

        /// <summary>
        /// The groups running, credited in the pace with the work they have probably done, as groups run at once hold part of the run's
        /// work until they end
        /// </summary>
        private readonly RunningGroups runningGroups = new();

        /// <param name="plannedGroups">The groups the run planned</param>
        /// <param name="plannedBytes">The bytes the run planned to read</param>
        public GroupByteProgress(int plannedGroups, long plannedBytes)
        {
            this.plannedGroups = plannedGroups;
            this.plannedBytes = plannedBytes;
        }

        /// <summary>
        /// Starts the next group and tells where the run is
        /// </summary>
        /// <param name="elapsed">Time the run has spent on its groups so far</param>
        /// <param name="groupBytesToRead">The bytes the group is to read, as its end will count them</param>
        public GroupProgressSnapshot StartGroup(TimeSpan elapsed, long groupBytesToRead = 0)
        {
            lock(this.updateLock)
            {
                ++this.groupsStarted;
                this.runningGroups.Start(this.groupsStarted, elapsed, groupBytesToRead);
                this.Sample(elapsed);
                return this.Snapshot(this.groupsStarted, elapsed);
            }
        }

        /// <summary>
        /// Counts a finished group and the bytes it was to read, done or failed alike, and tells where the run is
        /// </summary>
        /// <param name="groupBytesToRead">The bytes the group was to read</param>
        /// <param name="groupNumber">The group's number, as its start told it</param>
        /// <param name="elapsed">Time the run has spent on its groups so far</param>
        public GroupProgressSnapshot EndGroup(long groupBytesToRead, int groupNumber, TimeSpan elapsed)
        {
            lock(this.updateLock)
            {
                ++this.groupsFinished;
                this.bytesDone += groupBytesToRead;
                this.runningGroups.End(groupNumber, elapsed, groupBytesToRead);
                if(this.groupsFinished == 1)
                {
                    // the work in flight is credited from the first group's pace on, so the points before it counted the work otherwise
                    this.bytesPace.Restart();
                    this.groupsPace.Restart();
                }

                this.Sample(elapsed);
                return this.Snapshot(groupNumber, elapsed);
            }
        }

        /// <summary>
        /// Samples the work done for the pace, the groups running credited with what they have probably done; groups count in thousandths
        /// </summary>
        private void Sample(TimeSpan elapsed)
        {
            this.bytesPace.Add(elapsed, this.bytesDone + this.runningGroups.CreditBytes(elapsed));
            this.groupsPace.Add(elapsed, (1000L * this.groupsFinished) + this.runningGroups.CreditThousandthsOfGroups(elapsed));
        }

        /// <summary>
        /// Gets the time left by the recent pace of the measure the percent goes by; nothing is known of it until a group has finished
        /// </summary>
        private TimeSpan? Remaining(bool byBytes, long total, TimeSpan elapsed)
        {
            if(byBytes)
            {
                return this.bytesDone > 0 ? this.bytesPace.Remaining(this.bytesDone + this.runningGroups.CreditBytes(elapsed), total) : null;
            }

            return this.groupsFinished > 0 ? this.groupsPace.Remaining((1000L * this.groupsFinished) + this.runningGroups.CreditThousandthsOfGroups(elapsed), 1000L * total) : null;
        }

        private GroupProgressSnapshot Snapshot(int groupNumber, TimeSpan elapsed)
        {
            int groupsTotal = Math.Max(this.groupsStarted, this.plannedGroups);

            // a run past its planned bytes goes by groups, so a group running is never counted done
            bool byBytes = this.bytesDone < this.plannedBytes;
            long done = byBytes ? this.bytesDone : this.groupsFinished;
            long total = byBytes ? this.plannedBytes : groupsTotal;
            return new GroupProgressSnapshot(
                groupNumber,
                groupsTotal,
                this.groupsFinished,
                this.bytesDone,
                this.plannedBytes,
                ProgressMath.Percent(done, total),
                this.Remaining(byBytes, total, elapsed));
        }
    }

    /// <summary>
    /// Where a run of groups is as one starts
    /// </summary>
    internal readonly record struct GroupProgressSnapshot(int GroupNumber, int PlannedGroups, int GroupsFinished, long BytesDone, long PlannedBytes, double PercentDone, TimeSpan? EstimatedRemaining);
}
