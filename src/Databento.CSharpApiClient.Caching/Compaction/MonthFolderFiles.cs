using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Cache;

namespace Databento.CSharpApiClient.Caching.Compaction
{
    /// <summary>
    /// The archive files and day files of one month folder, by group, as the compactor and the export list them: the archive files and
    /// legacy day files in the folder itself, then the day files in its day folders, each in name order (ordinal)
    /// </summary>
    internal sealed class MonthFolderFiles
    {
        private MonthFolderFiles(IReadOnlyDictionary<string, IReadOnlyList<FoundDayFile>> dayFilesByGroup, IReadOnlyDictionary<string, IReadOnlyList<string>> archiveFilesByGroup)
        {
            this.DayFilesByGroup = dayFilesByGroup;
            this.ArchiveFilesByGroup = archiveFilesByGroup;
        }

        /// <summary>
        /// Gets the day files listed, by group, each group's in the order they were found; a day file supersedes the legacy one of its
        /// symbol-day, taking its place.
        /// </summary>
        public IReadOnlyDictionary<string, IReadOnlyList<FoundDayFile>> DayFilesByGroup { get; }

        /// <summary>
        /// Gets the paths of the archive files, by group, each group's in name order.
        /// </summary>
        public IReadOnlyDictionary<string, IReadOnlyList<string>> ArchiveFilesByGroup { get; }

        /// <summary>
        /// Lists a month folder
        /// </summary>
        /// <param name="directory">The month folder</param>
        /// <param name="dataset">The dataset the folder is of</param>
        /// <param name="schema">The schema the folder is of</param>
        /// <param name="year">The folder's year</param>
        /// <param name="month">The folder's month</param>
        /// <param name="cutoff">The cache's day cutoff tag</param>
        /// <param name="includeDay">Tells whether a day file of a UTC day is listed, called once for each day file found</param>
        /// <returns>The files listed</returns>
        public static MonthFolderFiles List(string directory, string dataset, string schema, int year, int month, string cutoff, Func<DateTime, bool> includeDay)
        {
            Dictionary<string, Dictionary<SymbolDayKey, FoundDayFile>> dayFilesByGroup = new(StringComparer.Ordinal);
            Dictionary<string, List<string>> archiveFilesByGroup = new(StringComparer.Ordinal);
            DirectoryInfo monthDirectory = new(directory);
            foreach(FileInfo file in monthDirectory.EnumerateFiles("*", SearchOption.TopDirectoryOnly).OrderBy(file => file.Name, StringComparer.Ordinal))
            {
                if(ArchiveFileName.TryParseGroup(file.Name, dataset, schema, year, month, cutoff, out string archiveGroup))
                {
                    if(!archiveFilesByGroup.TryGetValue(archiveGroup, out List<string> paths))
                    {
                        paths = new List<string>();
                        archiveFilesByGroup.Add(archiveGroup, paths);
                    }

                    paths.Add(file.FullName);
                    continue;
                }

                if(DayFileName.TryParseLegacy(file.Name, cutoff, out string rawSymbol, out DateTime date) && date.Year == year && date.Month == month)
                {
                    AddDayFile(dayFilesByGroup, dataset, file, rawSymbol, date, includeDay);
                }
            }

            int daysInMonth = DateTime.DaysInMonth(year, month);
            foreach(DirectoryInfo dayDirectory in monthDirectory.EnumerateDirectories().OrderBy(folder => folder.Name, StringComparer.Ordinal))
            {
                // the two digits the cache names a day folder with, and a day of the month
                if(dayDirectory.Name.Length != 2 || !int.TryParse(dayDirectory.Name, NumberStyles.None, CultureInfo.InvariantCulture, out int day) || day < 1 || day > daysInMonth)
                {
                    continue;
                }

                foreach(FileInfo file in dayDirectory.EnumerateFiles("*", SearchOption.TopDirectoryOnly).OrderBy(file => file.Name, StringComparer.Ordinal))
                {
                    if(DayFileName.TryParse(file.Name, cutoff, out string rawSymbol, out DateTime date) && date == new DateTime(year, month, day))
                    {
                        AddDayFile(dayFilesByGroup, dataset, file, rawSymbol, date, includeDay);
                    }
                }
            }

            return new MonthFolderFiles(
                dayFilesByGroup.ToDictionary(group => group.Key, group => (IReadOnlyList<FoundDayFile>)group.Value.Values.ToList(), StringComparer.Ordinal),
                archiveFilesByGroup.ToDictionary(group => group.Key, group => (IReadOnlyList<string>)group.Value, StringComparer.Ordinal));
        }

        private static void AddDayFile(
            Dictionary<string, Dictionary<SymbolDayKey, FoundDayFile>> dayFilesByGroup,
            string dataset,
            FileInfo file,
            string rawSymbol,
            DateTime date,
            Func<DateTime, bool> includeDay)
        {
            if(!includeDay(date))
            {
                return;
            }

            string group = ArchiveGroup.Of(dataset, rawSymbol);
            if(!dayFilesByGroup.TryGetValue(group, out Dictionary<SymbolDayKey, FoundDayFile> dayFiles))
            {
                dayFiles = new Dictionary<SymbolDayKey, FoundDayFile>();
                dayFilesByGroup.Add(group, dayFiles);
            }

            // a name stands for one symbol-day only, so each folder holds at most one day file of each; the legacy ones are listed first
            FoundDayFile found = new(file.FullName, rawSymbol, date, file.Length, file.LastWriteTimeUtc);
            SymbolDayKey key = new(rawSymbol, date.Day);
            dayFiles[key] = dayFiles.TryGetValue(key, out FoundDayFile legacy) ? found.Superseding(legacy) : found;
        }
    }
}
