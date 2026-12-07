using System.Collections.Generic;
using System.Threading;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// What a <see cref="DatabentoCacheVerifier"/> run read, and what it found it could not
    /// </summary>
    public sealed class CacheVerifyReport
    {
        private readonly object updateLock = new();

        private readonly List<CacheVerifyFailure> failures = new();

        private long dayFilesChecked;

        private long archiveFilesChecked;

        private long symbolDaysChecked;

        private long recordsChecked;

        private long legacyFilesIgnored;

        internal CacheVerifyReport(bool countsOnly)
        {
            this.CountsOnly = countsOnly;
        }

        /// <summary>
        /// Gets whether only the files' headers and indexes were read, no record decoded.
        /// </summary>
        public bool CountsOnly { get; }

        /// <summary>
        /// Gets whether the run was canceled before it read every file in scope.
        /// </summary>
        public bool Canceled { get; private set; }

        /// <summary>
        /// Gets whether every file in scope was read and none failed.
        /// </summary>
        public bool IsClean => !this.Canceled && this.Failures.Count == 0;

        /// <summary>
        /// Gets the files that failed, in no set order.
        /// </summary>
        public IReadOnlyList<CacheVerifyFailure> Failures
        {
            get
            {
                lock(this.updateLock)
                {
                    return this.failures.ToArray();
                }
            }
        }

        /// <summary>
        /// Gets the number of day files read, failed ones included.
        /// </summary>
        public long DayFilesChecked => Interlocked.Read(ref this.dayFilesChecked);

        /// <summary>
        /// Gets the number of archive files read, failed ones included.
        /// </summary>
        public long ArchiveFilesChecked => Interlocked.Read(ref this.archiveFilesChecked);

        /// <summary>
        /// Gets the number of symbol-days decoded and checked, from day files and archive files; 0 for a <see cref="CountsOnly"/> run.
        /// </summary>
        public long SymbolDaysChecked => Interlocked.Read(ref this.symbolDaysChecked);

        /// <summary>
        /// Gets the number of records decoded and checked; 0 for a <see cref="CountsOnly"/> run.
        /// </summary>
        public long RecordsChecked => Interlocked.Read(ref this.recordsChecked);

        /// <summary>
        /// Gets the number of gzipped JSON day files (<c>.json.gz</c>) found, which versions before 1.7.0 wrote: this version ignores them, and so does the run.
        /// </summary>
        public long LegacyFilesIgnored => Interlocked.Read(ref this.legacyFilesIgnored);

        /// <summary>
        /// Gets the number of backups read and checked, failed ones included.
        /// </summary>
        public int BackupsChecked { get; private set; }

        internal void DayFileChecked()
        {
            Interlocked.Increment(ref this.dayFilesChecked);
        }

        internal void ArchiveFileChecked()
        {
            Interlocked.Increment(ref this.archiveFilesChecked);
        }

        internal void SymbolDayChecked(int recordCount)
        {
            Interlocked.Increment(ref this.symbolDaysChecked);
            Interlocked.Add(ref this.recordsChecked, recordCount);
        }

        internal void AddLegacyFilesIgnored(long fileCount)
        {
            Interlocked.Add(ref this.legacyFilesIgnored, fileCount);
        }

        internal void BackupChecked()
        {
            this.BackupsChecked++;
        }

        internal int Fail(CacheVerifyFileKind fileKind, string path, string error)
        {
            lock(this.updateLock)
            {
                this.failures.Add(new CacheVerifyFailure(fileKind, path, error));
                return this.failures.Count;
            }
        }

        internal int GetFailureCount()
        {
            lock(this.updateLock)
            {
                return this.failures.Count;
            }
        }

        internal void RunCanceled()
        {
            this.Canceled = true;
        }
    }
}
