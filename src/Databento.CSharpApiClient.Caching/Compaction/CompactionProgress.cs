using System;

namespace Databento.CSharpApiClient.Caching.Compaction
{
    /// <summary>
    /// Tells how far a compaction run is and how long it should still take, by the day files compacted so far against those the planning
    /// pass found, or by the groups finished for a run that rewrites every group. Safe for groups compacted at once.
    /// </summary>
    internal sealed class CompactionProgress
    {
        private readonly object updateLock = new();

        private readonly int plannedGroups;

        private readonly long plannedDayFiles;

        private readonly bool paceByGroups;

        private int groupsStarted;

        private int groupsFinished;

        private long dayFilesDone;

        /// <param name="plannedGroups">The groups the planning pass found</param>
        /// <param name="plannedDayFiles">The day files the planning pass found</param>
        /// <param name="paceByGroups">Whether the estimate goes by groups finished rather than day files, for a rebuild, which rewrites every
        /// group, most with no day files</param>
        public CompactionProgress(int plannedGroups, long plannedDayFiles, bool paceByGroups = false)
        {
            this.plannedGroups = plannedGroups;
            this.plannedDayFiles = plannedDayFiles;
            this.paceByGroups = paceByGroups;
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
                TimeSpan? remaining = null;
                if(this.paceByGroups)
                {
                    if(this.groupsFinished > 0)
                    {
                        long groupsLeft = Math.Max(0, this.plannedGroups - this.groupsFinished);
                        remaining = TimeSpan.FromTicks((long)((double)elapsed.Ticks * groupsLeft / this.groupsFinished));
                    }
                }
                else if(this.dayFilesDone > 0)
                {
                    // day files saved during the run can outgrow the plan, which must not read as a negative wait
                    long dayFilesLeft = Math.Max(0, this.plannedDayFiles - this.dayFilesDone);
                    remaining = TimeSpan.FromTicks((long)((double)elapsed.Ticks * dayFilesLeft / this.dayFilesDone));
                }

                return new ArchiveCompactionProgress(relativeDirectory, group, dayFiles, this.groupsStarted, Math.Max(this.groupsStarted, this.plannedGroups), this.dayFilesDone, this.plannedDayFiles, elapsed, remaining);
            }
        }

        /// <summary>
        /// Counts a finished group and its day files, compacted or failed alike
        /// </summary>
        public void EndGroup(int dayFiles)
        {
            lock(this.updateLock)
            {
                ++this.groupsFinished;
                this.dayFilesDone += dayFiles;
            }
        }
    }
}
