using System;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// Where an unpack is as it starts a group-month, told through <see cref="ArchiveUnpackerOptions.Progress"/>. Group-months differ in size by orders of magnitude,
    /// so <see cref="PercentDone"/> and <see cref="EstimatedRemaining"/> go by the bytes of the archive files unpacked, not by group-months.
    /// </summary>
    public sealed class ArchiveUnpackProgress
    {
        internal ArchiveUnpackProgress(
            string relativeDirectory,
            string group,
            int groupNumber,
            int plannedGroups,
            int groupsFinished,
            long bytesDone,
            long plannedBytes,
            double percentDone,
            TimeSpan elapsed,
            TimeSpan? estimatedRemaining,
            bool groupEnded)
        {
            this.RelativeDirectory = relativeDirectory;
            this.Group = group;
            this.GroupNumber = groupNumber;
            this.PlannedGroups = plannedGroups;
            this.GroupsFinished = groupsFinished;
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
        /// Gets the group-month's number in the run, from 1.
        /// </summary>
        public int GroupNumber { get; }

        /// <summary>
        /// Gets the group-months the run listed when it started.
        /// </summary>
        public int PlannedGroups { get; }

        /// <summary>
        /// Gets the group-months finished so far, unpacked or failed alike: <see cref="GroupNumber"/> less one, or fewer while other group-months are unpacked at once.
        /// </summary>
        public int GroupsFinished { get; }

        /// <summary>
        /// Gets the bytes of the archive files of the group-months finished so far.
        /// </summary>
        public long BytesDone { get; }

        /// <summary>
        /// Gets the bytes of the archive files the run planned to unpack: each group-month's current full file and delta.
        /// </summary>
        public long PlannedBytes { get; }

        /// <summary>
        /// Gets how much of the run is done, from 0 to 100, which only the last group's finish reaches: <see cref="BytesDone"/> against <see cref="PlannedBytes"/>,
        /// or the group-months finished against those planned when no bytes were planned.
        /// </summary>
        public double PercentDone { get; }

        /// <summary>
        /// Gets the time the run has spent on its group-months so far.
        /// </summary>
        public TimeSpan Elapsed { get; }

        /// <summary>
        /// Gets the time the run should still take, by its recent pace: about its last 100 group-months or its last two minutes when they took less, or since the first group-month finished until
        /// then.
        /// <c>null</c> until a group-month has finished.
        /// </summary>
        public TimeSpan? EstimatedRemaining { get; }

        /// <summary>
        /// Gets whether the report is told as the group-month finishes, unpacked or failed, rather than as it starts. A run tells both, so it reports while every group-month of a run with fewer
        /// of them than <see cref="ArchiveUnpackerOptions.MaxParallelGroups"/> is running, and the last one's finish is told at 100.
        /// </summary>
        public bool GroupEnded { get; }
    }
}
