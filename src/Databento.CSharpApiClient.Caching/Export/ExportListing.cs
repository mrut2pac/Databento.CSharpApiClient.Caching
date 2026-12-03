using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Compaction;

namespace Databento.CSharpApiClient.Caching.Export
{
    /// <summary>
    /// Takes an export's snapshot: lists every group-month in its range with its day files and its current archive version, each file
    /// with its length and last write time. Files written after the listing are not in the export.
    /// </summary>
    internal static class ExportListing
    {
        /// <summary>
        /// Lists the group-months of the cache that the export's range covers, in dataset, schema, month and group order (ordinal)
        /// </summary>
        /// <param name="options">The export's options: its cache root and range</param>
        /// <param name="cutoff">The cache's day cutoff tag</param>
        /// <returns>The group-months, each with something to export: day files in the range, or an archive version</returns>
        public static IReadOnlyList<ExportGroupMonth> ListGroupMonths(CacheExportOptions options, string cutoff)
        {
            List<ExportGroupMonth> groupMonths = new();
            DateOnly firstDay = options.FirstDay ?? DateOnly.MinValue;
            DateOnly lastDay = options.LastDay ?? DateOnly.MaxValue;
            foreach(string datasetDirectory in Directory.EnumerateDirectories(options.CacheRoot).Order(StringComparer.Ordinal))
            {
                string dataset = Path.GetFileName(datasetDirectory);
                if(!DatabentoArchiveCompactor.IsDatasetName(dataset) || !IsSelected(options.Datasets, dataset))
                {
                    continue;
                }

                foreach(string schemaDirectory in Directory.EnumerateDirectories(datasetDirectory).Order(StringComparer.Ordinal))
                {
                    string schema = Path.GetFileName(schemaDirectory);
                    if(!IsSelected(options.Schemas, schema) || !ArchiveSchemaHandlers.TryGet(schema, out IArchiveSchemaHandler handler))
                    {
                        continue;
                    }

                    foreach((string monthDirectory, DateTime month) in DatabentoArchiveCompactor.EnumerateMonthDirectories(schemaDirectory))
                    {
                        DateOnly monthFirstDay = DateOnly.FromDateTime(month);
                        DateOnly monthLastDay = monthFirstDay.AddMonths(1).AddDays(-1);
                        if(monthLastDay < firstDay || monthFirstDay > lastDay)
                        {
                            continue;
                        }

                        DateOnly coveredFirstDay = monthFirstDay > firstDay ? monthFirstDay : firstDay;
                        DateOnly coveredLastDay = monthLastDay < lastDay ? monthLastDay : lastDay;
                        groupMonths.AddRange(ListMonth(options, handler, dataset, monthDirectory, month, cutoff, coveredFirstDay, coveredLastDay));
                    }
                }
            }

            return groupMonths;
        }

        private static bool IsSelected(IReadOnlyList<string> selected, string name)
        {
            return selected.Count == 0 || selected.Contains(name, StringComparer.Ordinal);
        }

        /// <summary>
        /// Lists a month folder's groups: the day files of the covered days, in the day folders and the legacy ones in the month folder, and
        /// each group's current archive version. A legacy day file of a symbol-day that also has a day file is superseded by it, as the
        /// cached client reads the day file first.
        /// </summary>
        private static IEnumerable<ExportGroupMonth> ListMonth(CacheExportOptions options, IArchiveSchemaHandler handler, string dataset, string monthDirectory, DateTime month, string cutoff, DateOnly firstDay, DateOnly lastDay)
        {
            int year = month.Year;
            int monthNumber = month.Month;
            MonthFolderFiles files = MonthFolderFiles.List(monthDirectory, dataset, handler.Schema, year, monthNumber, cutoff, date =>
            {
                DateOnly day = DateOnly.FromDateTime(date);
                return day >= firstDay && day <= lastDay;
            });

            foreach(string group in files.DayFilesByGroup.Keys.Union(files.ArchiveFilesByGroup.Keys).Where(group => IsSelected(options.Groups, group)).Order(StringComparer.Ordinal))
            {
                string prefix = ArchiveFileName.GetSearchPrefix(dataset, handler.Schema, group, year, monthNumber, cutoff);
                ArchiveVersion version = files.ArchiveFilesByGroup.TryGetValue(group, out IReadOnlyList<string> archiveFiles) ? ArchiveFileName.FindCurrentVersion(archiveFiles, prefix) : null;
                IReadOnlyList<FoundDayFile> dayFiles = files.DayFilesByGroup.GetValueOrDefault(group) ?? Array.Empty<FoundDayFile>();
                if(version == null && dayFiles.Count == 0)
                {
                    continue;
                }

                IReadOnlyList<ListedFile> versionFiles = version == null ? Array.Empty<ListedFile>() : version.Paths.Select(path => ListedFile.Of(new FileInfo(path))).ToList();
                yield return new ExportGroupMonth(handler, dataset, group, year, monthNumber, dayFiles, versionFiles, version?.Format, firstDay, lastDay);
            }
        }
    }
}
