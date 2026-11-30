using System;
using System.Collections.Generic;
using System.Linq;

using Databento.CSharpApiClient.Caching.Compaction;

namespace Databento.CSharpApiClient.Caching.Export
{
    /// <summary>
    /// One group-month of an export's snapshot: its day files in the export's range and its current archive version, as listed when the
    /// export started
    /// </summary>
    internal sealed class ExportGroupMonth
    {
        public ExportGroupMonth(IArchiveSchemaHandler handler, string dataset, string group, int year, int month, IReadOnlyList<FoundDayFile> dayFiles, IReadOnlyList<ListedFile> versionFiles, ArchiveFormat? versionFormat, DateOnly firstDay, DateOnly lastDay)
        {
            this.Handler = handler;
            this.Dataset = dataset;
            this.Group = group;
            this.Year = year;
            this.Month = month;
            this.DayFiles = dayFiles;
            this.VersionFiles = versionFiles;
            this.VersionFormat = versionFormat;
            this.FirstDay = firstDay;
            this.LastDay = lastDay;
        }

        /// <summary>
        /// Gets the handler of the group-month's schema.
        /// </summary>
        public IArchiveSchemaHandler Handler { get; }

        /// <summary>
        /// Gets the group-month's dataset, e.g. <c>OPRA.PILLAR</c>.
        /// </summary>
        public string Dataset { get; }

        /// <summary>
        /// Gets the group-month's schema, e.g. <c>cbbo-1m</c>.
        /// </summary>
        public string Schema => this.Handler.Schema;

        /// <summary>
        /// Gets the archive group, e.g. <c>SPXW.OPT</c>.
        /// </summary>
        public string Group { get; }

        /// <summary>
        /// Gets the group-month's year.
        /// </summary>
        public int Year { get; }

        /// <summary>
        /// Gets the group-month's month, 1 to 12.
        /// </summary>
        public int Month { get; }

        /// <summary>
        /// Gets the day files of the range's days, a legacy one superseded by the day file of its symbol-day.
        /// </summary>
        public IReadOnlyList<FoundDayFile> DayFiles { get; }

        /// <summary>
        /// Gets the current archive version's files, its full file then its delta, or none when the group-month has no version.
        /// </summary>
        public IReadOnlyList<ListedFile> VersionFiles { get; }

        /// <summary>
        /// Gets the current version's format, or <c>null</c> when there is none.
        /// </summary>
        public ArchiveFormat? VersionFormat { get; }

        /// <summary>
        /// Gets the first day of the month the export covers.
        /// </summary>
        public DateOnly FirstDay { get; }

        /// <summary>
        /// Gets the last day of the month the export covers.
        /// </summary>
        public DateOnly LastDay { get; }

        /// <summary>
        /// Gets the bytes an export of the group-month reads, for its progress: its day files, and its version's files in proportion to the
        /// days of the month the export covers, as only those are read
        /// </summary>
        public static long EstimateBytes(ExportGroupMonth groupMonth)
        {
            long dayFileBytes = groupMonth.DayFiles.Sum(dayFile => dayFile.Length);
            long versionBytes = groupMonth.VersionFiles.Sum(file => file.Length);
            int coveredDays = groupMonth.LastDay.DayNumber - groupMonth.FirstDay.DayNumber + 1;
            int daysInMonth = DateTime.DaysInMonth(groupMonth.Year, groupMonth.Month);
            return dayFileBytes + (long)((double)versionBytes * coveredDays / daysInMonth);
        }
    }
}
