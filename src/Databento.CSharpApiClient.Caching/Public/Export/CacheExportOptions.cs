using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.IO.Compression;
using System.Linq;

using Databento.CSharpApiClient.Caching.Common;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// Settings of a <see cref="DatabentoCacheExport"/> run: the cache, the folder the export goes to, what of the cache it holds, and how
    /// its Parquet files are written
    /// </summary>
    public sealed class CacheExportOptions
    {
        /// <summary>
        /// Gets or sets the cache's root folder. Required.
        /// </summary>
        public string CacheRoot { get; set; }

        /// <summary>
        /// Gets or sets the folder the export's folder is made in, which must exist. The export's folder must not be the cache root, hold it
        /// or sit inside it. Required.
        /// </summary>
        public string ParentDirectory { get; set; }

        /// <summary>
        /// Gets or sets the same as <see cref="ParentDirectory"/>, its name before 1.10.0.
        /// </summary>
        [Obsolete("Use ParentDirectory. Directory is removed in 2.0.0.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public string Directory { get => this.ParentDirectory; set => this.ParentDirectory = value; }

        /// <summary>
        /// Gets or sets where in <see cref="ParentDirectory"/> the export is written; <see cref="OutputDirectoryMode.Timestamped"/>, a new folder
        /// each run, by default.
        /// </summary>
        public OutputDirectoryMode OutputDirectoryMode { get; set; } = OutputDirectoryMode.Timestamped;

        /// <summary>
        /// Gets or sets the name of the export's folder for <see cref="OutputDirectoryMode.Fixed"/>, which requires one, or the prefix of
        /// each run's folder for <see cref="OutputDirectoryMode.Timestamped"/>, e.g. <c>FullData</c>; <c>null</c> by default.
        /// </summary>
        public string Label { get; set; }

        /// <summary>
        /// Gets or sets the datasets exported, as their folders are named, e.g. <c>OPRA.PILLAR</c>; empty, the default, for every dataset.
        /// </summary>
        public IReadOnlyList<string> Datasets { get; set; } = Array.Empty<string>();

        /// <summary>
        /// Gets or sets the schemas exported, as Databento names them, e.g. <c>cbbo-1m</c>; empty, the default, for every schema.
        /// </summary>
        public IReadOnlyList<string> Schemas { get; set; } = Array.Empty<string>();

        /// <summary>
        /// Gets or sets the archive groups exported, as archive file names carry them, e.g. <c>SPXW.OPT</c> for SPXW options or
        /// <c>MNQ.FUT</c> for MNQ futures; empty, the default, for every group.
        /// </summary>
        public IReadOnlyList<string> Groups { get; set; } = Array.Empty<string>();

        /// <summary>
        /// Gets or sets the first day exported, as the cache's day; <c>null</c> for no lower bound.
        /// </summary>
        public DateOnly? FirstDay { get; set; }

        /// <summary>
        /// Gets or sets the last day exported, as the cache's day; <c>null</c> for no upper bound.
        /// </summary>
        public DateOnly? LastDay { get; set; }

        /// <summary>
        /// Gets or sets the partition folders the files go into; <see cref="ExportPartitioning.Month"/> by default.
        /// </summary>
        public ExportPartitioning Partitioning { get; set; } = ExportPartitioning.Month;

        /// <summary>
        /// Gets or sets the rows per Parquet row group; 8,192 by default, as the cache's own Parquet files have.
        /// </summary>
        public int RowGroupSize { get; set; } = 8192;

        /// <summary>
        /// Gets or sets the compression of the Parquet columns; <see cref="ExportCompression.Zstd"/> by default.
        /// </summary>
        public ExportCompression Compression { get; set; } = ExportCompression.Zstd;

        /// <summary>
        /// Gets or sets how hard the compression works; <see cref="CompressionLevel.Optimal"/> by default.
        /// </summary>
        public CompressionLevel CompressionLevel { get; set; } = CompressionLevel.Optimal;

        /// <summary>
        /// Gets or sets the clock the export's start is read from, which names a Timestamped export's folder; the system's by default.
        /// </summary>
        internal TimeProvider Clock { get; set; } = TimeProvider.System;

        /// <summary>
        /// Gets or sets the same clock, the package's own tests' to set; leave it unset. Removed from the public API in 2.0.0.
        /// </summary>
        [Obsolete("TimeProvider is for this package's own tests; leave it unset. It is removed from the public API in 2.0.0.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public TimeProvider TimeProvider { get => this.Clock; set => this.Clock = value; }

        /// <summary>
        /// Gets or sets the logger of the run's steps and failures; <see cref="NullLogger.Instance"/> by default. A logger that throws loses
        /// its line and changes nothing.
        /// </summary>
        public ILogger Logger { get; set; } = NullLogger.Instance;

        /// <summary>
        /// Gets or sets what is told as each group-month starts: where the export is and how long it should still take; <c>null</c>, the
        /// default, for nothing. It is told on the export's thread, one report at a time. A handler that throws loses its report and changes
        /// nothing.
        /// </summary>
        public IProgress<CacheExportProgress> Progress { get; set; }

        /// <summary>
        /// Throws when a setting is missing or out of range
        /// </summary>
        /// <exception cref="ArgumentException">A setting is missing or out of range; the message names it</exception>
        internal void Validate()
        {
            if(string.IsNullOrWhiteSpace(this.CacheRoot))
            {
                throw Refuse(nameof(this.CacheRoot), "is required");
            }

            if(string.IsNullOrWhiteSpace(this.ParentDirectory))
            {
                throw Refuse(nameof(this.ParentDirectory), "is required");
            }

            if(!Enum.IsDefined(this.OutputDirectoryMode))
            {
                throw Refuse(nameof(this.OutputDirectoryMode), Invariant($"{(int)this.OutputDirectoryMode} is no defined value"));
            }

            if(this.OutputDirectoryMode == OutputDirectoryMode.Fixed && string.IsNullOrWhiteSpace(this.Label))
            {
                throw Refuse(nameof(this.Label), "is required with OutputDirectoryMode.Fixed: it names the export's folder");
            }

            if(this.Label != null
                && (string.IsNullOrWhiteSpace(this.Label)
                    || this.Label.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                    || this.Label.IndexOfAny(new[] { '/', '\\' }) >= 0
                    || this.Label.Trim('.').Length == 0))
            {
                throw Refuse(nameof(this.Label), Invariant($"'{this.Label}' is no folder name"));
            }

            ThrowIfBadNames(this.Datasets, nameof(this.Datasets));
            ThrowIfBadNames(this.Schemas, nameof(this.Schemas));
            ThrowIfBadNames(this.Groups, nameof(this.Groups));
            foreach(string dataset in this.Datasets.Where(dataset => !MonthFolders.IsDatasetName(dataset)))
            {
                throw Refuse(nameof(this.Datasets), Invariant($"holds {dataset}, which is no dataset name: Databento's are capitals, digits, dots and dashes, e.g. OPRA.PILLAR"));
            }

            foreach(string schema in this.Schemas.Where(schema => !ArchiveSchemaHandlers.TryGet(schema, out _)))
            {
                throw Refuse(nameof(this.Schemas), Invariant($"holds {schema}, which is no schema the cache archives, e.g. cbbo-1m"));
            }

            if(this.FirstDay > this.LastDay)
            {
                throw Refuse(nameof(this.FirstDay), Invariant($"{this.FirstDay:yyyy-MM-dd} is after {nameof(this.LastDay)} {this.LastDay:yyyy-MM-dd}"));
            }

            if(!Enum.IsDefined(this.Partitioning))
            {
                throw Refuse(nameof(this.Partitioning), Invariant($"{(int)this.Partitioning} is no defined value"));
            }

            if(this.RowGroupSize <= 0)
            {
                throw Refuse(nameof(this.RowGroupSize), Invariant($"{this.RowGroupSize} is not a positive number of rows"));
            }

            if(!Enum.IsDefined(this.Compression))
            {
                throw Refuse(nameof(this.Compression), Invariant($"{(int)this.Compression} is no defined value"));
            }

            if(!Enum.IsDefined(this.CompressionLevel))
            {
                throw Refuse(nameof(this.CompressionLevel), Invariant($"{(int)this.CompressionLevel} is no defined value"));
            }

            if(this.Clock == null)
            {
                throw Refuse("TimeProvider", "is required");
            }

            if(this.Logger == null)
            {
                throw Refuse(nameof(this.Logger), "is required");
            }
        }

        private static void ThrowIfBadNames(IReadOnlyList<string> names, string optionName)
        {
            if(names == null)
            {
                throw Refuse(optionName, "is required; an empty list exports everything");
            }

            foreach(string name in names)
            {
                if(string.IsNullOrWhiteSpace(name))
                {
                    throw Refuse(optionName, "holds an empty name");
                }
            }
        }

        private static ArgumentException Refuse(string optionName, string problem)
        {
            return new ArgumentException(Invariant($"{nameof(CacheExportOptions)}.{optionName} {problem}."));
        }
    }
}
