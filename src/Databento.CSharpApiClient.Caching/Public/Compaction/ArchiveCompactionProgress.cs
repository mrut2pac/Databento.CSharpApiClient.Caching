using System;
using System.ComponentModel;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// Where a compaction run is as it starts a group, told through <see cref="ArchiveCompactorOptions.Progress"/>. Groups differ in size by
    /// orders of magnitude, and a group rebuilt reads its whole archive file for even one new day file, so <see cref="PercentDone"/> and
    /// <see cref="EstimatedRemaining"/> go by the bytes the run reads (<see cref="PlannedBytes"/>), not by groups or day files: each
    /// group's day files, and the archive files it takes in, its full file and delta when it is rebuilt or converted, its previous delta when
    /// it gets the next one. A run that reads no bytes, its groups only cleaned, goes by groups finished.
    /// </summary>
    public sealed class ArchiveCompactionProgress
    {
        internal ArchiveCompactionProgress(
            string relativeDirectory,
            string group,
            int dayFileCount,
            int groupNumber,
            int plannedGroups,
            int groupsFinished,
            long dayFilesDone,
            long plannedDayFiles,
            long bytesDone,
            long plannedBytes,
            double percentDone,
            TimeSpan elapsed,
            TimeSpan? estimatedRemaining,
            bool groupEnded)
        {
            this.RelativeDirectory = relativeDirectory;
            this.Group = group;
            this.DayFileCount = dayFileCount;
            this.GroupNumber = groupNumber;
            this.PlannedGroups = plannedGroups;
            this.GroupsFinished = groupsFinished;
            this.DayFilesDone = dayFilesDone;
            this.PlannedDayFiles = plannedDayFiles;
            this.BytesDone = bytesDone;
            this.PlannedBytes = plannedBytes;
            this.PercentDone = percentDone;
            this.Elapsed = elapsed;
            this.EstimatedRemaining = estimatedRemaining;
            this.GroupEnded = groupEnded;
        }

        /// <summary>
        /// Gets the month folder of the group starting, under the cache root, e.g. <c>OPRA.PILLAR\cbbo-1m\2026\10</c>.
        /// </summary>
        public string RelativeDirectory { get; }

        /// <summary>
        /// Gets the group starting, e.g. <c>SPXW.OPT</c>.
        /// </summary>
        public string Group { get; }

        /// <summary>
        /// Gets the number of day files the group starting folds in.
        /// </summary>
        public int DayFileCount { get; }

        /// <summary>
        /// Gets the same as <see cref="DayFileCount"/>, its name before 1.10.0.
        /// </summary>
        [Obsolete("Use DayFileCount. DayFiles is removed in 2.0.0.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public int DayFiles => this.DayFileCount;

        /// <summary>
        /// Gets the group's number in the run, from 1.
        /// </summary>
        public int GroupNumber { get; }

        /// <summary>
        /// Gets the groups the run planned, which day files saved during the run can outgrow.
        /// </summary>
        public int PlannedGroups { get; }

        /// <summary>
        /// Gets the groups finished so far, compacted or failed alike: <see cref="GroupNumber"/> less one, or fewer while other groups are
        /// compacted at once.
        /// </summary>
        public int GroupsFinished { get; }

        /// <summary>
        /// Gets the day files of the groups finished so far, compacted or failed alike.
        /// </summary>
        public long DayFilesDone { get; }

        /// <summary>
        /// Gets the day files the run planned to compact.
        /// </summary>
        public long PlannedDayFiles { get; }

        /// <summary>
        /// Gets the bytes the groups finished so far were to read, compacted or failed alike.
        /// </summary>
        public long BytesDone { get; }

        /// <summary>
        /// Gets the bytes the run planned to read: the day files and the archive files its groups take in (see the class).
        /// </summary>
        public long PlannedBytes { get; }

        /// <summary>
        /// Gets how much of the run is done, from 0 to 100, which only the last group's finish reaches: <see cref="BytesDone"/> against <see cref="PlannedBytes"/>. A run that
        /// planned no bytes, or whose day files saved meanwhile outgrow its plan, goes by groups finished against those planned.
        /// </summary>
        public double PercentDone { get; }

        /// <summary>
        /// Gets the time the run has spent compacting so far.
        /// </summary>
        public TimeSpan Elapsed { get; }

        /// <summary>
        /// Gets the time the run should still take, by its recent pace (about its last 100 groups, or since the first group finished until then) over the measure <see cref="PercentDone"/> goes by.
        /// <c>null</c> until a group that read bytes has finished, or, for a run that goes by groups, until any group has finished.
        /// </summary>
        public TimeSpan? EstimatedRemaining { get; }

        /// <summary>
        /// Gets whether the report is told as <see cref="Group"/> finishes, compacted or failed, rather than as it starts. A run tells both,
        /// so it reports while every group of a run with fewer groups than <see cref="ArchiveCompactorOptions.MaxParallelGroups"/> is
        /// running, and the last group's finish is told at 100.
        /// </summary>
        public bool GroupEnded { get; }
    }
}
