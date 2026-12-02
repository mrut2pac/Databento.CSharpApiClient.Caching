using System;

using Databento.CSharpApiClient.Caching.Progress;

namespace Databento.CSharpApiClient.Caching.Compaction
{
    /// <summary>
    /// Tells how far a compaction run is and how long it should still take, by the bytes of the groups finished so far against the bytes
    /// the planning pass found the run would read (<see cref="CompactionWork.EstimateBytes"/>): day files, and the archive files a group
    /// rebuilds or extends. Groups differ in size by orders of magnitude, and a rebuild reads its whole version for one new day file, so
    /// neither groups nor day files are a pace. A run that plans no bytes, or outgrows those it planned, goes by groups finished. Safe for
    /// groups compacted at once.
    /// </summary>
    internal sealed class CompactionProgress
    {
        private readonly object updateLock = new();

        private readonly int plannedGroups;

        private readonly long plannedDayFiles;

        private readonly long plannedBytes;

        private int groupsStarted;

        private int groupsFinished;

        private long dayFilesDone;

        private long bytesDone;

        private readonly PaceWindow bytesPace = new();

        private readonly PaceWindow groupsPace = new();

        /// <summary>
        /// The groups running, credited in the pace with the work they have probably done, as groups compacted at once hold part of the
        /// run's work until they end
        /// </summary>
        private readonly RunningGroups runningGroups = new();

        /// <param name="plannedGroups">The groups the planning pass found</param>
        /// <param name="plannedDayFiles">The day files the planning pass found</param>
        /// <param name="plannedBytes">The bytes the planning pass found the groups would read</param>
        public CompactionProgress(int plannedGroups, long plannedDayFiles, long plannedBytes)
        {
            this.plannedGroups = plannedGroups;
            this.plannedDayFiles = plannedDayFiles;
            this.plannedBytes = plannedBytes;
        }

        /// <summary>
        /// Starts the next group and tells where the run is
        /// </summary>
        /// <param name="relativeDirectory">The group's month folder under the cache root</param>
        /// <param name="group">The group</param>
        /// <param name="dayFileCount">The number of day files the group folds in</param>
        /// <param name="elapsed">Time the run has spent compacting so far</param>
        /// <param name="groupBytesToRead">The bytes the group is to read, as its end will count them</param>
        /// <returns>The progress</returns>
        public ArchiveCompactionProgress StartGroup(string relativeDirectory, string group, int dayFileCount, TimeSpan elapsed, long groupBytesToRead = 0)
        {
            lock(this.updateLock)
            {
                ++this.groupsStarted;
                this.runningGroups.Start(this.groupsStarted, elapsed, groupBytesToRead);
                this.Sample(elapsed);
                return this.Snapshot(relativeDirectory, group, dayFileCount, this.groupsStarted, elapsed, groupEnded: false);
            }
        }

        /// <summary>
        /// Counts a finished group, its day files and the bytes it was to read, compacted or failed alike, and tells where the run is
        /// </summary>
        /// <param name="relativeDirectory">The group's month folder under the cache root</param>
        /// <param name="group">The group</param>
        /// <param name="dayFileCount">The number of day files the group folded in</param>
        /// <param name="groupBytesToRead">The bytes the group was to read</param>
        /// <param name="groupNumber">The group's number, as its start told it</param>
        /// <param name="elapsed">Time the run has spent compacting so far</param>
        /// <returns>The progress</returns>
        public ArchiveCompactionProgress EndGroup(string relativeDirectory, string group, int dayFileCount, long groupBytesToRead, int groupNumber, TimeSpan elapsed)
        {
            lock(this.updateLock)
            {
                ++this.groupsFinished;
                this.dayFilesDone += dayFileCount;
                this.bytesDone += groupBytesToRead;
                this.runningGroups.End(groupNumber, elapsed, groupBytesToRead);
                if(this.groupsFinished == 1)
                {
                    // the work in flight is credited from the first group's pace on, so the points before it counted the work otherwise
                    this.bytesPace.Restart();
                    this.groupsPace.Restart();
                }

                this.Sample(elapsed);
                return this.Snapshot(relativeDirectory, group, dayFileCount, groupNumber, elapsed, groupEnded: true);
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

        private ArchiveCompactionProgress Snapshot(string relativeDirectory, string group, int dayFileCount, int groupNumber, TimeSpan elapsed, bool groupEnded)
        {
            int groupsTotal = Math.Max(this.groupsStarted, this.plannedGroups);

            // bytes saved during the run can outgrow the plan, which goes by groups from then on, so a group running is never counted done
            bool byBytes = this.bytesDone < this.plannedBytes;
            long done = byBytes ? this.bytesDone : this.groupsFinished;
            long total = byBytes ? this.plannedBytes : groupsTotal;
            // nothing is known of the pace until a group has finished
            TimeSpan? remaining = null;
            if(byBytes && this.bytesDone > 0)
            {
                remaining = this.bytesPace.Remaining(this.bytesDone + this.runningGroups.CreditBytes(elapsed), total);
            }
            else if(!byBytes && this.groupsFinished > 0)
            {
                remaining = this.groupsPace.Remaining((1000L * this.groupsFinished) + this.runningGroups.CreditThousandthsOfGroups(elapsed), 1000L * total);
            }
            return new ArchiveCompactionProgress(relativeDirectory, group, dayFileCount, groupNumber, groupsTotal, this.groupsFinished, this.dayFilesDone, this.plannedDayFiles, this.bytesDone, this.plannedBytes, 100.0 * done / total, elapsed, remaining, groupEnded);
        }
    }
}
