using System;
using System.Globalization;
using System.IO;

namespace Databento.CSharpApiClient.Caching.Cache
{
    /// <summary>
    /// Names the day files of the cache, one per symbol and UTC day: <c>&lt;symbol&gt;_&lt;yyyy-MM-dd&gt;.&lt;cutoff&gt;.dbn.zst</c>, or <c>.dbnday</c> for the order-book schemas
    /// (see <see cref="DbnDayFile"/>), the symbol escaped (see <see cref="SymbolEscaping"/>), in the folder
    /// <c>&lt;root&gt;\&lt;dataset&gt;\&lt;schema&gt;\&lt;yyyy&gt;\&lt;MM&gt;\&lt;dd&gt;</c> of its day.
    /// </summary>
    internal static class DayFileName
    {
        /// <summary>
        /// Extension of a day file of every schema but the order-book ones: DBN, zstd-compressed
        /// </summary>
        public const string Extension = ".dbn.zst";

        /// <summary>
        /// Extension of a gzipped JSON day file, which versions before 1.7.0 wrote and this version ignores
        /// </summary>
        public const string LegacyJsonExtension = ".json.gz";

        private const string DateFormat = "yyyy-MM-dd";

        /// <summary>
        /// Gets a day file's name
        /// </summary>
        /// <param name="symbol">Databento raw symbol</param>
        /// <param name="date">UTC day</param>
        /// <param name="cutoff">Day cutoff tag of the cache, see <see cref="CacheMetadata.DayCutoff"/></param>
        /// <param name="extension">The extension, <see cref="Extension"/> or <see cref="DbnDayFile.Extension"/>, as <see cref="GetExtension"/> gives it for the schema</param>
        /// <returns>The file name, e.g. <c>SPXW%20%20261016C06600000_2026-10-16.UTC.dbn.zst</c></returns>
        public static string Format(string symbol, DateTime date, string cutoff, string extension = Extension)
        {
            ArgumentException.ThrowIfNullOrEmpty(cutoff);

            return SymbolEscaping.Escape(symbol) + "_" + date.ToString(DateFormat, CultureInfo.InvariantCulture) + "." + cutoff + extension;
        }

        /// <summary>
        /// Gets the extension a schema's day files are written with: <see cref="DbnDayFile.Extension"/> for the order-book schemas, <see cref="Extension"/> for the rest
        /// </summary>
        public static string GetExtension(string schema)
        {
            return DbnDayFile.IsUsedFor(schema) ? DbnDayFile.Extension : Extension;
        }

        /// <summary>
        /// Reads a day file's name, of either extension. A name of another cutoff or extension, or written in any form <see cref="Format"/> does not write, is not one.
        /// </summary>
        /// <param name="fileName">File name, without its folder</param>
        /// <param name="cutoff">Day cutoff tag of the cache</param>
        /// <param name="symbol">The raw symbol</param>
        /// <param name="date">The UTC day</param>
        /// <returns><c>true</c> when the name is a day file's of this cutoff</returns>
        public static bool TryParse(string fileName, string cutoff, out string symbol, out DateTime date)
        {
            ArgumentNullException.ThrowIfNull(fileName);
            ArgumentException.ThrowIfNullOrEmpty(cutoff);

            symbol = null;
            date = default;
            string suffix = "." + cutoff + Extension;
            if(!fileName.EndsWith(suffix, StringComparison.Ordinal))
            {
                suffix = "." + cutoff + DbnDayFile.Extension;
                if(!fileName.EndsWith(suffix, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            string baseName = fileName.Substring(0, fileName.Length - suffix.Length);
            int separatorIndex = baseName.LastIndexOf('_');
            if(separatorIndex < 1
                || !DateTime.TryParseExact(baseName.AsSpan(separatorIndex + 1), DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out date)
                || !SymbolEscaping.TryUnescape(baseName.Substring(0, separatorIndex), out symbol))
            {
                symbol = null;
                date = default;
                return false;
            }

            return true;
        }

        /// <summary>
        /// Tells whether a path ends as a day file's, of either extension
        /// </summary>
        public static bool IsDayFile(string path)
        {
            ArgumentNullException.ThrowIfNull(path);

            return path.EndsWith(Extension, StringComparison.Ordinal) || DbnDayFile.IsDbnDayFilePath(path);
        }

        /// <summary>
        /// Gets the folder of a schema's files for a month: <c>&lt;root&gt;\&lt;dataset&gt;\&lt;schema&gt;\&lt;yyyy&gt;\&lt;MM&gt;</c>, which holds the day folders
        /// and the archive files
        /// </summary>
        /// <param name="cacheRoot">Cache root</param>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="schema">Databento schema, e.g. <c>cbbo-1m</c></param>
        /// <param name="year">Year</param>
        /// <param name="month">Month, 1 to 12</param>
        /// <returns>The folder's path</returns>
        public static string GetMonthDirectory(string cacheRoot, string dataset, string schema, int year, int month)
        {
            return Path.Combine(cacheRoot, dataset, schema, year.ToString("0000", CultureInfo.InvariantCulture), month.ToString("00", CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// Gets the folder of a day's day files in its month folder: <c>&lt;month folder&gt;\&lt;dd&gt;</c>
        /// </summary>
        /// <param name="monthDirectory">The day's month folder, see <see cref="GetMonthDirectory"/></param>
        /// <param name="day">Day of the month, 1 to 31</param>
        /// <returns>The folder's path</returns>
        public static string GetDayDirectory(string monthDirectory, int day)
        {
            return Path.Combine(monthDirectory, day.ToString("00", CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// Gets the path of a day file in its day folder
        /// </summary>
        /// <param name="monthDirectory">The day's month folder</param>
        /// <param name="symbol">Databento raw symbol</param>
        /// <param name="date">UTC day</param>
        /// <param name="cutoff">Day cutoff tag of the cache</param>
        /// <param name="extension">The extension, as <see cref="GetExtension"/> gives it for the schema</param>
        public static string GetPath(string monthDirectory, string symbol, DateTime date, string cutoff, string extension = Extension)
        {
            return Path.Combine(GetDayDirectory(monthDirectory, date.Day), Format(symbol, date, cutoff, extension));
        }
    }
}
