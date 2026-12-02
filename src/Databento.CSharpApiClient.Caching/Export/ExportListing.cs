using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Cache;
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
            Dictionary<string, Dictionary<(string RawSymbol, int Day), FoundDayFile>> dayFilesByGroup = new(StringComparer.Ordinal);
            Dictionary<string, List<string>> archiveFilesByGroup = new(StringComparer.Ordinal);
            DirectoryInfo directory = new(monthDirectory);
            foreach(FileInfo file in directory.EnumerateFiles("*", SearchOption.TopDirectoryOnly).OrderBy(file => file.Name, StringComparer.Ordinal))
            {
                if(ArchiveFileName.TryParseGroup(file.Name, dataset, handler.Schema, year, monthNumber, cutoff, out string archiveGroup))
                {
                    if(!archiveFilesByGroup.TryGetValue(archiveGroup, out List<string> paths))
                    {
                        paths = new List<string>();
                        archiveFilesByGroup.Add(archiveGroup, paths);
                    }

                    paths.Add(file.FullName);
                    continue;
                }

                if(DayFileName.TryParseLegacy(file.Name, cutoff, out string rawSymbol, out DateTime date) && date.Year == year && date.Month == monthNumber)
                {
                    AddDayFile(dayFilesByGroup, dataset, file, rawSymbol, date, firstDay, lastDay);
                }
            }

            int daysInMonth = DateTime.DaysInMonth(year, monthNumber);
            foreach(DirectoryInfo dayDirectory in directory.EnumerateDirectories().OrderBy(folder => folder.Name, StringComparer.Ordinal))
            {
                // the two digits the cache names a day folder with, and a day of the month
                if(dayDirectory.Name.Length != 2 || !int.TryParse(dayDirectory.Name, NumberStyles.None, CultureInfo.InvariantCulture, out int day) || day < 1 || day > daysInMonth)
                {
                    continue;
                }

                foreach(FileInfo file in dayDirectory.EnumerateFiles("*", SearchOption.TopDirectoryOnly).OrderBy(file => file.Name, StringComparer.Ordinal))
                {
                    if(DayFileName.TryParse(file.Name, cutoff, out string rawSymbol, out DateTime date) && date == new DateTime(year, monthNumber, day))
                    {
                        AddDayFile(dayFilesByGroup, dataset, file, rawSymbol, date, firstDay, lastDay);
                    }
                }
            }

            foreach(string group in dayFilesByGroup.Keys.Union(archiveFilesByGroup.Keys).Where(group => IsSelected(options.Groups, group)).Order(StringComparer.Ordinal))
            {
                string prefix = ArchiveFileName.GetSearchPrefix(dataset, handler.Schema, group, year, monthNumber, cutoff);
                ArchiveVersion version = archiveFilesByGroup.TryGetValue(group, out List<string> archiveFiles) ? ArchiveFileName.FindCurrentVersion(archiveFiles, prefix) : null;
                IReadOnlyList<FoundDayFile> dayFiles = dayFilesByGroup.TryGetValue(group, out Dictionary<(string RawSymbol, int Day), FoundDayFile> found) ? found.Values.ToList() : Array.Empty<FoundDayFile>();
                if(version == null && dayFiles.Count == 0)
                {
                    continue;
                }

                IReadOnlyList<ListedFile> versionFiles = version == null ? Array.Empty<ListedFile>() : version.Paths.Select(path => ListedFile.Of(new FileInfo(path))).ToList();
                yield return new ExportGroupMonth(handler, dataset, group, year, monthNumber, dayFiles, versionFiles, version?.Format, firstDay, lastDay);
            }
        }

        private static void AddDayFile(Dictionary<string, Dictionary<(string RawSymbol, int Day), FoundDayFile>> dayFilesByGroup, string dataset, FileInfo file, string rawSymbol, DateTime date, DateOnly firstDay, DateOnly lastDay)
        {
            DateOnly day = DateOnly.FromDateTime(date);
            if(day < firstDay || day > lastDay)
            {
                return;
            }

            string group = ArchiveGroup.Of(dataset, rawSymbol);
            if(!dayFilesByGroup.TryGetValue(group, out Dictionary<(string RawSymbol, int Day), FoundDayFile> dayFiles))
            {
                dayFiles = new Dictionary<(string RawSymbol, int Day), FoundDayFile>();
                dayFilesByGroup.Add(group, dayFiles);
            }

            // the legacy day files are listed first, so a day file found for the same symbol-day supersedes one
            FoundDayFile found = new(file.FullName, rawSymbol, date, file.Length, file.LastWriteTimeUtc);
            dayFiles[(rawSymbol, date.Day)] = dayFiles.TryGetValue((rawSymbol, date.Day), out FoundDayFile legacy) ? found.Superseding(legacy) : found;
        }
    }
}
