using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

using Databento.CSharpApiClient.Caching.Archive;

namespace Databento.CSharpApiClient.Caching.Compaction
{
    /// <summary>
    /// What a compaction and an export share in reading their sources: a group-month's day files and its current archive version
    /// </summary>
    internal static class SourceReads
    {
        /// <summary>
        /// Tells whether reading a day file or an archive file failed on the file rather than on a fault: its contents, the disk, or the
        /// access to it
        /// </summary>
        public static bool IsUnreadable(Exception ex)
        {
            return ex is InvalidDataException || ex is JsonException || ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException;
        }

        /// <summary>
        /// Finds the copy of a symbol-day a version serves: the newest of its files that lists the day, its delta before its full file
        /// </summary>
        /// <param name="versionFiles">The version's files, full file first</param>
        /// <param name="symbol">The symbol</param>
        /// <param name="day">The day of the month</param>
        /// <returns>The file, or <c>null</c> when none lists the day</returns>
        public static IArchiveFileReader<TRecord> FindServedCopy<TRecord>(IReadOnlyList<IArchiveFileReader<TRecord>> versionFiles, string symbol, int day)
            where TRecord : class
        {
            for(int i = versionFiles.Count - 1; i >= 0; --i)
            {
                if(versionFiles[i].Index.TryLocate(symbol, day, out _))
                {
                    return versionFiles[i];
                }
            }

            return null;
        }
    }
}
