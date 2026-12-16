using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;

namespace Databento.CSharpApiClient.Caching.Tool.Commands
{
    /// <summary>
    /// What the commands write and parse alike: progress lines, lists in a text report, and day and month arguments
    /// </summary>
    internal static class CommandText
    {
        /// <summary>
        /// Writes a progress line: how far, how long, how long still, and what
        /// </summary>
        public static string FormatProgress(double? percentDone, TimeSpan elapsed, TimeSpan? estimatedRemaining, string detail)
        {
            string percent = percentDone.HasValue ? Invariant($"{percentDone.Value,5:F1}%") : "     ";
            string remaining = estimatedRemaining.HasValue ? Invariant($", {FormatDuration(estimatedRemaining.Value)} left") : string.Empty;
            return Invariant($"{percent} {FormatDuration(elapsed)}{remaining}  {detail}");
        }

        /// <summary>
        /// Writes the line naming a folder a run left files in, with their count and size, for its user to delete
        /// </summary>
        public static void WriteLeftFolder(TextWriter output, LeftFolder folder)
        {
            output.WriteLine(Invariant($"Left {folder.Path}, with {folder.FileCount:N0} file(s), {ReportOutput.FormatBytes(folder.TotalBytes)} in it; delete it once nothing uses them."));
        }

        /// <summary>
        /// Describes what a folder holds, those of its subfolders included, as far as they can be listed: <c>12 file(s), 3.4 GB</c>
        /// </summary>
        public static string DescribeFolderFiles(string folder)
        {
            int fileCount = 0;
            long totalBytes = 0;
            try
            {
                foreach(FileInfo file in new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories))
                {
                    ++fileCount;
                    totalBytes += file.Length;
                }
            }
            catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException)
            {
                // what could be listed is told
            }

            return Invariant($"{fileCount:N0} file(s), {ReportOutput.FormatBytes(totalBytes)}");
        }

        /// <summary>
        /// Runs a backup or a restore and, when it fails or is canceled after creating its staging folder and leaving files in it, says so on the error output before
        /// the failure goes on, as no report is written then
        /// </summary>
        public static async Task<T> RunNamingLeftStagingFolderAsync<T>(ToolContext context, string stagingFolder, Func<Task<T>> run)
        {
            bool existedBefore = Directory.Exists(stagingFolder);
            try
            {
                return await run().ConfigureAwait(false);
            }
            catch
            {
                if(!existedBefore && Directory.Exists(stagingFolder))
                {
                    context.Error.WriteLine(Invariant($"Left {Path.GetFullPath(stagingFolder)}, with {DescribeFolderFiles(stagingFolder)} in it; delete it once nothing uses them."));
                }

                throw;
            }
        }

        /// <summary>
        /// Writes a duration as hours, minutes and seconds
        /// </summary>
        public static string FormatDuration(TimeSpan duration)
        {
            return duration.TotalHours >= 1 ? Invariant($"{(int)duration.TotalHours}h{duration.Minutes:00}m") : Invariant($"{duration.Minutes}m{duration.Seconds:00}s");
        }

        /// <summary>
        /// Writes a titled list, at most a number of its items and how many more there are, nothing when it is empty
        /// </summary>
        public static void WriteList<T>(TextWriter output, string title, IReadOnlyList<T> items, Func<T, string> formatItem, int maxItems = 20)
        {
            if(items.Count == 0)
            {
                return;
            }

            output.WriteLine(Invariant($"{title} ({items.Count:N0}):"));
            for(int i = 0; i < items.Count && i < maxItems; i++)
            {
                output.WriteLine(Invariant($"  {formatItem(items[i])}"));
            }

            if(items.Count > maxItems)
            {
                output.WriteLine(Invariant($"  and {items.Count - maxItems:N0} more; --json lists them all"));
            }
        }

        /// <summary>
        /// Parses a UTC day, <c>yyyy-MM-dd</c>
        /// </summary>
        /// <exception cref="UsageException">The text is no such day</exception>
        public static DateOnly ParseDay(string text, string optionName)
        {
            if(!DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly day))
            {
                throw new UsageException(Invariant($"{optionName} {text} is no day: give it as yyyy-MM-dd."));
            }

            return day;
        }

        /// <summary>
        /// Parses a UTC day, or <c>null</c> for no text
        /// </summary>
        public static DateOnly? ParseOptionalDay(string text, string optionName)
        {
            return text == null ? null : ParseDay(text, optionName);
        }

        /// <summary>
        /// Parses a month, <c>yyyy-MM</c>, as its first day, or <c>null</c> for no text
        /// </summary>
        /// <exception cref="UsageException">The text is no such month</exception>
        public static DateOnly? ParseOptionalMonth(string text, string optionName)
        {
            if(text == null)
            {
                return null;
            }

            if(!DateOnly.TryParseExact(text, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly month))
            {
                throw new UsageException(Invariant($"{optionName} {text} is no month: give it as yyyy-MM."));
            }

            return month;
        }

        /// <summary>
        /// Parses a size in bytes, a whole number with an optional suffix <c>K</c>, <c>M</c>, <c>G</c> or <c>T</c> for 1024 to the first to fourth power, as <c>split -b</c> reads it,
        /// or 0 for no text
        /// </summary>
        /// <exception cref="UsageException">The text is no such size</exception>
        public static long ParseOptionalByteSize(string text, string optionName)
        {
            if(text == null)
            {
                return 0;
            }

            string digits = text.Trim();
            int shift = digits.Length == 0 ? 0 : char.ToUpperInvariant(digits[^1]) switch
            {
                'K' => 10,
                'M' => 20,
                'G' => 30,
                'T' => 40,
                _ => 0,
            };

            if(shift > 0)
            {
                digits = digits[..^1];
            }

            if(!long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out long count) || count > long.MaxValue >> shift)
            {
                throw new UsageException(Invariant($"{optionName} {text} is no size: give it in bytes, or with K, M, G or T, as 4000M or 4G."));
            }

            return count << shift;
        }
    }
}
