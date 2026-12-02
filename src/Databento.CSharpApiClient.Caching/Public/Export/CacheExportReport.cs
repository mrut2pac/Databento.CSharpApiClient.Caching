using System;
using System.Collections.Generic;
using System.ComponentModel;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// What an export wrote and where, what it left out and why, and which incomplete exports of earlier runs it cleaned up. Paths of files
    /// are relative to the export's folder, with forward slashes, as in its manifest.
    /// </summary>
    public sealed class CacheExportReport
    {
        private readonly object updateLock = new();

        private readonly List<string> filesWritten = new();

        private readonly List<ExportLeftOutFile> leftOut = new();

        internal CacheExportReport()
        {
        }

        /// <summary>
        /// Gets the files written, each by its path under the export's folder.
        /// </summary>
        public IReadOnlyList<string> FilesWritten
        {
            get
            {
                lock(this.updateLock)
                {
                    return this.filesWritten.ToArray();
                }
            }
        }

        /// <summary>
        /// Gets the files left out, each with why; the rest of the export was still published.
        /// </summary>
        public IReadOnlyList<ExportLeftOutFile> LeftOutFiles
        {
            get
            {
                lock(this.updateLock)
                {
                    return this.leftOut.ToArray();
                }
            }
        }

        /// <summary>
        /// Gets the same as <see cref="LeftOutFiles"/>, its name before 1.10.0.
        /// </summary>
        [Obsolete("Use LeftOutFiles. LeftOut is removed in 2.0.0.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public IReadOnlyList<ExportLeftOutFile> LeftOut => this.LeftOutFiles;

        /// <summary>
        /// Gets the number of symbol-days written, those cached as empty included.
        /// </summary>
        public long SymbolDaysWritten { get; private set; }

        /// <summary>
        /// Gets the number of rows written.
        /// </summary>
        public long RowsWritten { get; private set; }

        /// <summary>
        /// Gets the size of the files written, the manifest included, in bytes.
        /// </summary>
        public long BytesWritten { get; private set; }

        /// <summary>
        /// Gets the folder the export was written to.
        /// </summary>
        public string ExportDirectory { get; private set; }

        /// <summary>
        /// Gets the folders of exports that earlier runs left incomplete, such as at a power loss, which this run deleted: each held only
        /// files its run had recorded writing.
        /// </summary>
        public IReadOnlyList<string> IncompleteExportsDeleted { get; private set; } = Array.Empty<string>();

        /// <summary>
        /// Gets the folders of exports that earlier runs left incomplete and that also hold files no export wrote: the export's own files
        /// were deleted and the folder kept, so delete it once the other files are not needed.
        /// </summary>
        public IReadOnlyList<string> IncompleteExportsKept { get; private set; } = Array.Empty<string>();

        /// <summary>
        /// Gets how long the export took.
        /// </summary>
        public TimeSpan Elapsed { get; private set; }

        internal void FileWritten(string path, long symbolDayCount, long rowCount, long fileBytes)
        {
            lock(this.updateLock)
            {
                this.filesWritten.Add(path);
                this.SymbolDaysWritten += symbolDayCount;
                this.RowsWritten += rowCount;
                this.BytesWritten += fileBytes;
            }
        }

        internal void ManifestWritten(long manifestBytes)
        {
            lock(this.updateLock)
            {
                this.BytesWritten += manifestBytes;
            }
        }

        internal void FileLeftOut(string path, string reason)
        {
            lock(this.updateLock)
            {
                this.leftOut.Add(new ExportLeftOutFile(path, reason));
            }
        }

        internal void SetExportDirectory(string directory)
        {
            this.ExportDirectory = directory;
        }

        internal void SetIncompleteExports(IReadOnlyList<string> deletedFolders, IReadOnlyList<string> keptFolders)
        {
            this.IncompleteExportsDeleted = deletedFolders;
            this.IncompleteExportsKept = keptFolders;
        }

        internal void SetElapsed(TimeSpan elapsed)
        {
            this.Elapsed = elapsed;
        }
    }
}
