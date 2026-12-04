using System;
using System.Collections.Generic;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Logging;

using Microsoft.Extensions.Logging;

namespace Databento.CSharpApiClient.Caching.Export
{
    /// <summary>
    /// A file an export wrote: its path under the export's folder, the days it holds, and what it holds
    /// </summary>
    internal sealed record ExportedFile(string RelativePath, DateOnly FirstDay, DateOnly LastDay, long SymbolDayCount, long RowCount, long Length, DateTime LastWriteUtc);

    /// <summary>
    /// What every group-month of one export shares: where it writes, how, and what it wrote and left out so far
    /// </summary>
    internal sealed class ExportRun
    {
        private readonly object updateLock = new();

        private readonly List<ExportedFile> files = new();

        private readonly List<ExportLeftOutFile> leftOutFiles = new();

        public ExportRun(string exportDirectory, ExportPartitioning partitioning, ExportParquetSettings settings, ILogger logger)
        {
            this.ExportDirectory = exportDirectory;
            this.Partitioning = partitioning;
            this.Settings = settings;
            this.Logger = logger;
        }

        /// <summary>
        /// Gets the folder the export is written to.
        /// </summary>
        public string ExportDirectory { get; }

        /// <summary>
        /// Gets whether the export writes month or day partition folders.
        /// </summary>
        public ExportPartitioning Partitioning { get; }

        /// <summary>
        /// Gets the Parquet settings the files are written with.
        /// </summary>
        public ExportParquetSettings Settings { get; }

        /// <summary>
        /// Gets the run's logger.
        /// </summary>
        public ILogger Logger { get; }

        /// <summary>
        /// Gets or sets what tests run once a group-month's archive files are open and before any is read, such as deleting one.
        /// </summary>
        public Action OnVersionOpened { get; init; }

        /// <summary>
        /// Gets or sets what is told each file's path relative to the export folder, with forward slashes, before the file is created, so
        /// the run's journal lists it.
        /// </summary>
        public Action<string> OnFileStarting { get; init; }

        /// <summary>
        /// Gets the files written so far.
        /// </summary>
        public IReadOnlyList<ExportedFile> Files
        {
            get
            {
                lock(this.updateLock)
                {
                    return this.files.ToArray();
                }
            }
        }

        /// <summary>
        /// Gets the files left out so far.
        /// </summary>
        public IReadOnlyList<ExportLeftOutFile> LeftOutFiles
        {
            get
            {
                lock(this.updateLock)
                {
                    return this.leftOutFiles.ToArray();
                }
            }
        }

        /// <summary>
        /// Records a file the run wrote
        /// </summary>
        public void AddWrittenFile(ExportedFile file)
        {
            lock(this.updateLock)
            {
                this.files.Add(file);
            }
        }

        /// <summary>
        /// Records and logs a file the run left out, whole, and why
        /// </summary>
        public void AddLeftOutFile(string path, string reason)
        {
            lock(this.updateLock)
            {
                this.leftOutFiles.Add(new ExportLeftOutFile(path, reason));
            }

            this.Logger.ExportFileLeftOut(path, reason);
        }
    }
}
