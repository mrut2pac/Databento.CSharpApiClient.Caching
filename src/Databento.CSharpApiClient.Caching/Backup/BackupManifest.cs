using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Databento.CSharpApiClient.Caching.Backup
{
    /// <summary>
    /// The last entry of a backup tar: when the backup was taken and every file it holds, with its size and SHA-256; in a split backup, the files of its part and which part it is
    /// </summary>
    internal sealed class BackupManifest
    {
        /// <summary>
        /// Gets or sets the layout version of the manifest.
        /// </summary>
        [JsonPropertyName("format_version")]
        public int FormatVersion { get; set; }

        /// <summary>
        /// Gets or sets when the backup started, UTC, which names it.
        /// </summary>
        [JsonPropertyName("run_start_utc")]
        public DateTime RunStartUtc { get; set; }

        /// <summary>
        /// Gets or sets the number of files the backup holds.
        /// </summary>
        [JsonPropertyName("file_count")]
        public int FileCount { get; set; }

        /// <summary>
        /// Gets or sets the bytes of all the files together.
        /// </summary>
        [JsonPropertyName("total_bytes")]
        public long TotalBytes { get; set; }

        /// <summary>
        /// Gets or sets which part of a split backup this tar is, from 1, or <c>null</c> for a backup of one tar, whose manifest leaves it out, as before parts.
        /// </summary>
        [JsonPropertyName("part")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? Part { get; set; }

        /// <summary>
        /// Gets or sets how many parts the split backup this tar is a part of has, or <c>null</c> for a backup of one tar. Each part says so, so any one of them shows a part the store lost.
        /// </summary>
        [JsonPropertyName("part_count")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? PartCount { get; set; }

        /// <summary>
        /// Gets or sets the files, in the order they are in the tar.
        /// </summary>
        [JsonPropertyName("files")]
        public List<BackupManifestFile> Files { get; set; } = new List<BackupManifestFile>();
    }
}
