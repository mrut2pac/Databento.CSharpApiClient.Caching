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
        public GroupProgressSnapshot StartGroup(TimeSpan elapsed)
        {
            lock(this.updateLock)
            {
                ++this.groupsStarted;
                int groupsTotal = Math.Max(this.groupsStarted, this.plannedGroups);

                // the group starting is not done, so a run past its planned bytes goes by groups and stays under 100
                bool byBytes = this.bytesDone < this.plannedBytes;
                long done = byBytes ? this.bytesDone : this.groupsFinished;
                long total = byBytes ? this.plannedBytes : groupsTotal;
                return new GroupProgressSnapshot(this.groupsStarted, groupsTotal, this.groupsFinished, this.bytesDone, this.plannedBytes, ProgressMath.Percent(done, total), ProgressMath.Remaining(elapsed, done, total));
            }
        }

        /// <summary>
        /// Counts a finished group and the bytes it was to read, done or failed alike
        /// </summary>
        public void EndGroup(long bytes)
        {
            lock(this.updateLock)
            {
                ++this.groupsFinished;
                this.bytesDone += bytes;
            }
        }
    }

    /// <summary>
    /// Where a run of groups is as one starts
    /// </summary>
    internal readonly record struct GroupProgressSnapshot(int GroupNumber, int PlannedGroups, int GroupsFinished, long BytesDone, long PlannedBytes, double PercentDone, TimeSpan? EstimatedRemaining);
}
