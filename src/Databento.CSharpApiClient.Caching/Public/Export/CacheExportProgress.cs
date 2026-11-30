using System;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// Where an export is as it starts a group-month, told through <see cref="CacheExportOptions.Progress"/>. The export writes its
    /// group-months one after another, in the order it listed them. Group-months differ in size by orders of magnitude, so
    /// <see cref="PercentDone"/> and <see cref="EstimatedRemaining"/> go by the bytes the export reads (<see cref="PlannedBytes"/>), not by
    /// group-months: each group-month's day files, and its archive files in proportion to the days of the month the export covers. An export
    /// that reads no bytes goes by group-months finished.
    /// </summary>
    public sealed class CacheExportProgress
    {
        internal CacheExportProgress(string dataset, string schema, string group, int year, int month, int groupMonthNumber, int plannedGroupMonths, long bytesDone, long plannedBytes, TimeSpan elapsed, Progress.PaceWindow bytesPace, Progress.PaceWindow groupMonthsPace)
        {
            this.Dataset = dataset;
            this.Schema = schema;
            this.Group = group;
            this.Year = year;
            this.Month = month;
            this.GroupMonthNumber = groupMonthNumber;
            this.PlannedGroupMonths = plannedGroupMonths;
            this.GroupMonthsFinished = groupMonthNumber - 1;
            this.BytesDone = bytesDone;
            this.PlannedBytes = plannedBytes;
            this.Elapsed = elapsed;

            // the group-month starting is not done, so the percent stays under 100
            bool byBytes = bytesDone < plannedBytes;
            long done = byBytes ? bytesDone : this.GroupMonthsFinished;
            long total = byBytes ? plannedBytes : plannedGroupMonths;
            this.PercentDone = total <= 0 ? 0 : 100.0 * done / total;
            this.EstimatedRemaining = (byBytes ? bytesPace : groupMonthsPace).Remaining(done, total);
        }

        /// <summary>
        /// Gets the dataset of the group-month starting, e.g. <c>OPRA.PILLAR</c>.
        /// </summary>
        public string Dataset { get; }

        /// <summary>
        /// Gets the schema of the group-month starting, e.g. <c>cbbo-1m</c>.
        /// </summary>
        public string Schema { get; }

        /// <summary>
        /// Gets the archive group of the group-month starting, e.g. <c>SPXW.OPT</c>.
        /// </summary>
        public string Group { get; }

        /// <summary>
        /// Gets the year of the group-month starting.
        /// </summary>
        public int Year { get; }

        /// <summary>
        /// Gets the month of the group-month starting, 1 to 12.
        /// </summary>
        public int Month { get; }

        /// <summary>
        /// Gets the group-month's number in the export, from 1.
        /// </summary>
        public int GroupMonthNumber { get; }

        /// <summary>
        /// Gets the group-months the export listed when it started, its snapshot of the cache; with
        /// <see cref="ExportPartitioning.Day"/>, a group-month writes a file for each of its days.
        /// </summary>
        public int PlannedGroupMonths { get; }

        /// <summary>
        /// Gets the group-months finished so far, written or left out alike: <see cref="GroupMonthNumber"/> less one.
        /// </summary>
        public int GroupMonthsFinished { get; }

        /// <summary>
        /// Gets the bytes of the group-months finished so far, as <see cref="PlannedBytes"/> counts them.
        /// </summary>
        public long BytesDone { get; }

        /// <summary>
        /// Gets the bytes the export plans to read: each group-month's day files, and its archive files in proportion to the days of the
        /// month the export covers, as only those are read.
        /// </summary>
        public long PlannedBytes { get; }

        /// <summary>
        /// Gets how much of the export is done, from 0 to under 100: <see cref="BytesDone"/> against <see cref="PlannedBytes"/>, or the
        /// group-months finished against those planned when no bytes were planned.
        /// </summary>
        public double PercentDone { get; }

        /// <summary>
        /// Gets the time the export has spent on its group-months so far, from the end of its listing; the cleanup of earlier exports and
        /// the listing before it are not counted.
        /// </summary>
        public TimeSpan Elapsed { get; }

        /// <summary>
        /// Gets the time the export should still take, by its recent pace (its last 200 group-months, or since the start until then), before it writes its manifest; <c>null</c> until a group-month
        /// that read bytes has finished.
        /// </summary>
        public TimeSpan? EstimatedRemaining { get; }
    }
}
