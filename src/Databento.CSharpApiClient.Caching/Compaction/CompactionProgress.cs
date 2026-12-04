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
        /// <summary>
        /// Keeps the day files done in step with the groups' snapshot they are reported with
        /// </summary>
        private readonly object updateLock = new();

        /// <summary>
        /// The pace by bytes or groups, which the unpacker's progress goes by too
        /// </summary>
        private readonly GroupByteProgress groupProgress;

        private readonly long plannedDayFiles;

        private long dayFilesDone;

        /// <param name="plannedGroups">The groups the planning pass found</param>
        /// <param name="plannedDayFiles">The day files the planning pass found</param>
        /// <param name="plannedBytes">The bytes the planning pass found the groups would read</param>
        public CompactionProgress(int plannedGroups, long plannedDayFiles, long plannedBytes)
        {
            this.groupProgress = new GroupByteProgress(plannedGroups, plannedBytes);
            this.plannedDayFiles = plannedDayFiles;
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
                GroupProgressSnapshot snapshot = this.groupProgress.StartGroup(elapsed, groupBytesToRead);
                return this.ToProgress(relativeDirectory, group, dayFileCount, snapshot, elapsed, groupEnded: false);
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
                this.dayFilesDone += dayFileCount;
                GroupProgressSnapshot snapshot = this.groupProgress.EndGroup(groupBytesToRead, groupNumber, elapsed);
                return this.ToProgress(relativeDirectory, group, dayFileCount, snapshot, elapsed, groupEnded: true);
            }
        }

        private ArchiveCompactionProgress ToProgress(string relativeDirectory, string group, int dayFileCount, GroupProgressSnapshot snapshot, TimeSpan elapsed, bool groupEnded)
        {
            return new ArchiveCompactionProgress(
                relativeDirectory,
                group,
                dayFileCount,
                snapshot.GroupNumber,
                snapshot.PlannedGroups,
                snapshot.GroupsFinished,
                this.dayFilesDone,
                this.plannedDayFiles,
                snapshot.BytesDone,
                snapshot.PlannedBytes,
                snapshot.PercentDone,
                elapsed,
                snapshot.EstimatedRemaining,
                groupEnded);
        }
    }
}
