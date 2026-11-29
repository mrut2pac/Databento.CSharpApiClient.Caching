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

        [JsonPropertyName("format_version")]
        public int FormatVersion { get; set; }

        /// <summary>
        /// Gets or sets when the export started, which is when its snapshot of the cache was taken.
        /// </summary>
        [JsonPropertyName("started_utc")]
        public DateTime StartedUtc { get; set; }

        [JsonPropertyName("ended_utc")]
        public DateTime EndedUtc { get; set; }

        [JsonPropertyName("package_version")]
        public string PackageVersion { get; set; }

        [JsonPropertyName("cache_root")]
        public string CacheRoot { get; set; }

        [JsonPropertyName("options")]
        public ExportManifestOptions Options { get; set; }

        [JsonPropertyName("files")]
        public List<ExportManifestFile> Files { get; set; } = new();

        [JsonPropertyName("left_out")]
        public List<ExportManifestLeftOut> LeftOut { get; set; } = new();
    }

    /// <summary>
    /// The options an export ran with, as its manifest records them
    /// </summary>
    internal sealed class ExportManifestOptions
    {
        [JsonPropertyName("datasets")]
        public IReadOnlyList<string> Datasets { get; set; }

        [JsonPropertyName("schemas")]
        public IReadOnlyList<string> Schemas { get; set; }

        [JsonPropertyName("groups")]
        public IReadOnlyList<string> Groups { get; set; }

        [JsonPropertyName("first_day")]
        public DateOnly? FirstDay { get; set; }

        [JsonPropertyName("last_day")]
        public DateOnly? LastDay { get; set; }

        [JsonPropertyName("partitioning")]
        public string Partitioning { get; set; }

        [JsonPropertyName("row_group_size")]
        public int RowGroupSize { get; set; }

        [JsonPropertyName("compression")]
        public string Compression { get; set; }

        [JsonPropertyName("compression_level")]
        public string CompressionLevel { get; set; }
    }

    /// <summary>
    /// A file an export wrote, as its manifest lists it
    /// </summary>
    internal sealed class ExportManifestFile
    {
        [JsonPropertyName("path")]
        public string Path { get; set; }

        [JsonPropertyName("first_day")]
        public DateOnly FirstDay { get; set; }

        [JsonPropertyName("last_day")]
        public DateOnly LastDay { get; set; }

        [JsonPropertyName("symbol_days")]
        public long SymbolDays { get; set; }

        [JsonPropertyName("rows")]
        public long Rows { get; set; }

        [JsonPropertyName("bytes")]
        public long Bytes { get; set; }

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
        [JsonPropertyName("path")]
        public string Path { get; set; }

        [JsonPropertyName("reason")]
        public string Reason { get; set; }
    }
}
