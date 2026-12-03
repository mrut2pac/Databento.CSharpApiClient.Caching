using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Databento.CSharpApiClient.Caching.Compaction
{
    /// <summary>
    /// Walks the cache root's month folders, <c>dataset\schema\yyyy\MM</c>, for the compactor, the unpacker and the export
    /// </summary>
    internal static class MonthFolders
    {
        /// <summary>
        /// Enumerates the month folders of every dataset's archived schemas, in dataset, schema and month order (ordinal), as they are
        /// asked for
        /// </summary>
        /// <param name="cacheRoot">The cache root</param>
        /// <param name="keepDataset">Tells whether a dataset's folders are walked</param>
        /// <param name="keepSchema">Tells whether a schema's folders are walked</param>
        /// <param name="onSkipped">Told the folder, relative to the root, of each that is no dataset's or no archived schema's; may be <c>null</c></param>
        /// <returns>The month folders</returns>
        public static IEnumerable<MonthFolder> Enumerate(string cacheRoot, Func<string, bool> keepDataset, Func<string, bool> keepSchema, Action<string> onSkipped = null)
        {
            foreach(string datasetDirectory in Directory.EnumerateDirectories(cacheRoot).Order(StringComparer.Ordinal))
            {
                string dataset = Path.GetFileName(datasetDirectory);
                if(!IsDatasetName(dataset))
                {
                    onSkipped?.Invoke(dataset);
                    continue;
                }

                if(!keepDataset(dataset))
                {
                    continue;
                }

                foreach(string schemaDirectory in Directory.EnumerateDirectories(datasetDirectory).Order(StringComparer.Ordinal))
                {
                    string schema = Path.GetFileName(schemaDirectory);
                    if(!ArchiveSchemaHandlers.TryGet(schema, out IArchiveSchemaHandler handler))
                    {
                        onSkipped?.Invoke(Path.Combine(dataset, schema));
                        continue;
                    }

                    if(!keepSchema(schema))
                    {
                        continue;
                    }

                    foreach(string yearDirectory in Directory.EnumerateDirectories(schemaDirectory).Order(StringComparer.Ordinal))
                    {
                        string yearName = Path.GetFileName(yearDirectory);
                        if(yearName.Length != 4 || !int.TryParse(yearName, NumberStyles.None, CultureInfo.InvariantCulture, out int year) || year < 1900)
                        {
                            continue;
                        }

                        foreach(string monthDirectory in Directory.EnumerateDirectories(yearDirectory).Order(StringComparer.Ordinal))
                        {
                            string monthName = Path.GetFileName(monthDirectory);
                            if(monthName.Length == 2 && int.TryParse(monthName, NumberStyles.None, CultureInfo.InvariantCulture, out int month) && month >= 1 && month <= 12)
                            {
                                yield return new MonthFolder(handler, dataset, monthDirectory, new DateTime(year, month, 1));
                            }
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Whether a folder name can be a Databento dataset's, e.g. <c>OPRA.PILLAR</c>: ASCII capitals, digits, <c>.</c> and <c>-</c>, as
        /// Databento names its datasets
        /// </summary>
        public static bool IsDatasetName(string name)
        {
            return name.Length > 0 && name.All(character => char.IsAsciiLetterUpper(character) || char.IsAsciiDigit(character) || character == '.' || character == '-');
        }
    }

    /// <summary>
    /// A <c>yyyy\MM</c> folder of a dataset's schema, and its month
    /// </summary>
    internal readonly record struct MonthFolder(IArchiveSchemaHandler Handler, string Dataset, string DirectoryPath, DateTime Month);
}
