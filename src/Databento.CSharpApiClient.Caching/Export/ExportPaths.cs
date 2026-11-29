using System;
using System.IO;

using Databento.CSharpApiClient.Caching.Cache;

namespace Databento.CSharpApiClient.Caching.Export
{
    /// <summary>
    /// The paths of an export's files under its folder, in Hive partition folders: <c>dataset=/schema=/month=</c> or <c>day=</c>, then a
    /// file per group
    /// </summary>
    internal static class ExportPaths
    {
        /// <summary>
        /// The name of the export's manifest, at the top of its folder
        /// </summary>
        public const string ManifestFileName = "export-manifest.json";

        /// <summary>
        /// The name of the manifest's SHA-256, beside it, in the format <c>sha256sum</c> writes and checks
        /// </summary>
        public const string ManifestHashFileName = ManifestFileName + ".sha256";

        /// <summary>
        /// Gets the path of a group's file of a partition, relative to the export's folder
        /// </summary>
        /// <param name="dataset">Dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="schema">Schema, e.g. <c>cbbo-1m</c></param>
        /// <param name="partitioning">Month or day partition folders</param>
        /// <param name="day">A day of the partition; only its month counts for <see cref="ExportPartitioning.Month"/></param>
        /// <param name="group">Archive group, e.g. <c>SPXW.OPT</c>, escaped as archive file names escape it</param>
        public static string FileOf(string dataset, string schema, ExportPartitioning partitioning, DateOnly day, string group)
        {
            string partition = partitioning == ExportPartitioning.Day ? Invariant($"day={day:yyyy-MM-dd}") : Invariant($"month={day:yyyy-MM}");
            return Path.Combine("dataset=" + dataset, "schema=" + schema, partition, SymbolEscaping.Escape(group) + ".parquet");
        }

        /// <summary>
        /// Gets the path that stands for every day file of a group-month, as a report names them when they are all left out
        /// </summary>
        public static string DayFilesOf(string dataset, string schema, int year, int month, string group)
        {
            return Path.Combine("dataset=" + dataset, "schema=" + schema, Invariant($"day={year:0000}-{month:00}-*"), SymbolEscaping.Escape(group) + ".parquet");
        }
    }
}
