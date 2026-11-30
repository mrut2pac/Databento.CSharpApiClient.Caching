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
        /// <param name="dayFiles">The number of day files the group folds in</param>
        /// <param name="elapsed">Time the run has spent compacting so far</param>
        /// <returns>The progress</returns>
        public ArchiveCompactionProgress StartGroup(string relativeDirectory, string group, int dayFiles, TimeSpan elapsed)
        {
            lock(this.updateLock)
            {
                ++this.groupsStarted;
                return this.Snapshot(relativeDirectory, group, dayFiles, this.groupsStarted, elapsed, groupEnded: false);
            }
        }

        /// <summary>
        /// Counts a finished group, its day files and the bytes it was to read, compacted or failed alike, and tells where the run is
        /// </summary>
        /// <param name="relativeDirectory">The group's month folder under the cache root</param>
        /// <param name="group">The group</param>
        /// <param name="dayFiles">The number of day files the group folded in</param>
        /// <param name="bytes">The bytes the group was to read</param>
        /// <param name="groupNumber">The group's number, as its start told it</param>
        /// <param name="elapsed">Time the run has spent compacting so far</param>
        /// <returns>The progress</returns>
        public ArchiveCompactionProgress EndGroup(string relativeDirectory, string group, int dayFiles, long bytes, int groupNumber, TimeSpan elapsed)
        {
            lock(this.updateLock)
            {
                ++this.groupsFinished;
                this.dayFilesDone += dayFiles;
                this.bytesDone += bytes;
                this.bytesPace.Add(elapsed, this.bytesDone);
                this.groupsPace.Add(elapsed, this.groupsFinished);
                return this.Snapshot(relativeDirectory, group, dayFiles, groupNumber, elapsed, groupEnded: true);
            }
        }

        private ArchiveCompactionProgress Snapshot(string relativeDirectory, string group, int dayFiles, int groupNumber, TimeSpan elapsed, bool groupEnded)
        {
            int groupsTotal = Math.Max(this.groupsStarted, this.plannedGroups);

            // bytes saved during the run can outgrow the plan, which goes by groups from then on, so a group running is never counted done
            bool byBytes = this.bytesDone < this.plannedBytes;
            long done = byBytes ? this.bytesDone : this.groupsFinished;
            long total = byBytes ? this.plannedBytes : groupsTotal;
            TimeSpan? remaining = (byBytes ? this.bytesPace : this.groupsPace).Remaining(done, total);
            return new ArchiveCompactionProgress(relativeDirectory, group, dayFiles, groupNumber, groupsTotal, this.groupsFinished, this.dayFilesDone, this.plannedDayFiles, this.bytesDone, this.plannedBytes, 100.0 * done / total, elapsed, remaining, groupEnded);
        }
    }
}
