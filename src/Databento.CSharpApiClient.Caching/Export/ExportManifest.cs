using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Databento.CSharpApiClient.Caching.Export
{
    /// <summary>
    /// <c>export-manifest.json</c>: what an export is, for whoever reads it. Its paths use forward slashes, as Hive readers name files.
    /// </summary>
    internal sealed class ExportManifest
    {
        /// <summary>
        /// The manifest's format version
        /// </summary>
        public const int CurrentFormatVersion = 1;

        /// <summary>
        /// Gets or sets the manifest's format version, <see cref="CurrentFormatVersion"/> for this package's exports.
        /// </summary>
        [JsonPropertyName("format_version")]
        public int FormatVersion { get; set; }

        /// <summary>
        /// Gets or sets when the export started, which is when its snapshot of the cache was taken.
        /// </summary>
        [JsonPropertyName("started_utc")]
        public DateTime StartedUtc { get; set; }

        /// <summary>
        /// Gets or sets when the export ended, once every file was written.
        /// </summary>
        [JsonPropertyName("ended_utc")]
        public DateTime EndedUtc { get; set; }

        /// <summary>
        /// Gets or sets the version of the package that wrote the export.
        /// </summary>
        [JsonPropertyName("package_version")]
        public string PackageVersion { get; set; }

        /// <summary>
        /// Gets or sets the cache root the export read.
        /// </summary>
        [JsonPropertyName("cache_root")]
        public string CacheRoot { get; set; }

        /// <summary>
        /// Gets or sets the options the export ran with.
        /// </summary>
        [JsonPropertyName("options")]
        public ExportManifestOptions Options { get; set; }

        /// <summary>
        /// Gets or sets the files the export wrote.
        /// </summary>
        [JsonPropertyName("files")]
        public List<ExportManifestFile> Files { get; set; } = new();

        /// <summary>
        /// Gets or sets the files the export left out.
        /// </summary>
        [JsonPropertyName("left_out")]
        public List<ExportManifestLeftOut> LeftOut { get; set; } = new();
    }

    /// <summary>
    /// The options an export ran with, as its manifest records them
    /// </summary>
    internal sealed class ExportManifestOptions
    {
        /// <summary>
        /// Gets or sets the datasets exported; empty for every dataset.
        /// </summary>
        [JsonPropertyName("datasets")]
        public IReadOnlyList<string> Datasets { get; set; }

        /// <summary>
        /// Gets or sets the schemas exported; empty for every schema.
        /// </summary>
        [JsonPropertyName("schemas")]
        public IReadOnlyList<string> Schemas { get; set; }

        /// <summary>
        /// Gets or sets the archive groups exported; empty for every group.
        /// </summary>
        [JsonPropertyName("groups")]
        public IReadOnlyList<string> Groups { get; set; }

        /// <summary>
        /// Gets or sets the first day exported; <c>null</c> for no lower bound.
        /// </summary>
        [JsonPropertyName("first_day")]
        public DateOnly? FirstDay { get; set; }

        /// <summary>
        /// Gets or sets the last day exported; <c>null</c> for no upper bound.
        /// </summary>
        [JsonPropertyName("last_day")]
        public DateOnly? LastDay { get; set; }

        /// <summary>
        /// Gets or sets the partition folders, <c>Month</c> or <c>Day</c>.
        /// </summary>
        [JsonPropertyName("partitioning")]
        public string Partitioning { get; set; }

        /// <summary>
        /// Gets or sets the most rows a Parquet row group holds.
        /// </summary>
        [JsonPropertyName("row_group_size")]
        public int RowGroupSize { get; set; }

        /// <summary>
        /// Gets or sets the Parquet compression codec, e.g. <c>Zstd</c>.
        /// </summary>
        [JsonPropertyName("compression")]
        public string Compression { get; set; }

        /// <summary>
        /// Gets or sets how hard the compression worked, e.g. <c>Optimal</c>.
        /// </summary>
        [JsonPropertyName("compression_level")]
        public string CompressionLevel { get; set; }
    }

    /// <summary>
    /// A file an export wrote, as its manifest lists it
    /// </summary>
    internal sealed class ExportManifestFile
    {
        /// <summary>
        /// Gets or sets the file's path under the export's folder, with forward slashes.
        /// </summary>
        [JsonPropertyName("path")]
        public string RelativePath { get; set; }

        /// <summary>
        /// Gets or sets the first day the file holds.
        /// </summary>
        [JsonPropertyName("first_day")]
        public DateOnly FirstDay { get; set; }

        /// <summary>
        /// Gets or sets the last day the file holds.
        /// </summary>
        [JsonPropertyName("last_day")]
        public DateOnly LastDay { get; set; }

        /// <summary>
        /// Gets or sets how many symbol-days the file holds.
        /// </summary>
        [JsonPropertyName("symbol_days")]
        public long SymbolDayCount { get; set; }

        /// <summary>
        /// Gets or sets how many rows the file holds.
        /// </summary>
        [JsonPropertyName("rows")]
        public long RowCount { get; set; }

        /// <summary>
        /// Gets or sets the file's size in bytes.
        /// </summary>
        [JsonPropertyName("bytes")]
        public long Length { get; set; }

        /// <summary>
        /// Gets or sets the file's last write time once it was written, so a later run can tell it is still the export's.
        /// </summary>
        [JsonPropertyName("last_write_utc")]
        public DateTime LastWriteUtc { get; set; }
    }

    /// <summary>
    /// A file an export left out, as its manifest lists it
    /// </summary>
    internal sealed class ExportManifestLeftOut
    {
        /// <summary>
        /// Gets or sets the path the file would have had under the export's folder, with forward slashes.
        /// </summary>
        [JsonPropertyName("path")]
        public string RelativePath { get; set; }

        /// <summary>
        /// Gets or sets why the file was left out.
        /// </summary>
        [JsonPropertyName("reason")]
        public string Reason { get; set; }
    }
}
