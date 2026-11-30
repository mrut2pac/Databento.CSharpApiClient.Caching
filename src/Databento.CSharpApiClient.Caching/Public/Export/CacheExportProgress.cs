using System;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// Where an export is as it starts a group-month, told through <see cref="CacheExportOptions.Progress"/>. The export writes its
    /// group-months one after another, in the order it listed them, and its percent and estimate go by group-months finished.
    /// </summary>
    public sealed class CacheExportProgress
    {
        internal CacheExportProgress(string dataset, string schema, string group, int year, int month, int groupMonthNumber, int plannedGroupMonths, TimeSpan elapsed)
        {
            this.Dataset = dataset;
            this.Schema = schema;
            this.Group = group;
            this.Year = year;
            this.Month = month;
            this.GroupMonthNumber = groupMonthNumber;
            this.PlannedGroupMonths = plannedGroupMonths;
            this.GroupMonthsFinished = groupMonthNumber - 1;
            this.PercentDone = 100.0 * this.GroupMonthsFinished / plannedGroupMonths;
            this.Elapsed = elapsed;
            if(this.GroupMonthsFinished > 0)
            {
                long left = plannedGroupMonths - this.GroupMonthsFinished;
                this.EstimatedRemaining = TimeSpan.FromTicks((long)((double)elapsed.Ticks * left / this.GroupMonthsFinished));
            }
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
        /// Gets how much of the export is done, from 0 to under 100: the group-months finished against those planned.
        /// </summary>
        public double PercentDone { get; }

        /// <summary>
        /// Gets the time the export has spent on its group-months so far, from the end of its listing; the cleanup of earlier exports and
        /// the listing before it are not counted.
        /// </summary>
        public TimeSpan Elapsed { get; }

        /// <summary>
        /// Gets the time the export should still take, by its pace so far over group-months, before it writes its manifest; <c>null</c> until
        /// a group-month has finished. Group-months differ in size, so the estimate settles as more of them finish.
        /// </summary>
        public TimeSpan? EstimatedRemaining { get; }
    }
}
