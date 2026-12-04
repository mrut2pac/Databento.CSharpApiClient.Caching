using System;
using System.ComponentModel;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// Where a batch call is: told at each poll of a job Databento is running, as its files start downloading and about a hundred times while they download,
    /// and as its day files start being saved and after each file read.
    /// A batch folder ingested on its own has only the saving step.
    /// <see cref="PercentDone"/> is the step's: Databento's own while it runs the job, the bytes downloaded, then the files read.
    /// No estimate of the whole is given, as Databento's queue and running time are not known ahead.
    /// </summary>
    public sealed class BatchProgress
    {
        internal BatchProgress(BatchPhase phase, string jobId, int jobNumber, int jobCount, double percentDone, int filesDone, int fileCount, long bytesDone, long plannedBytes, TimeSpan elapsed)
        {
            this.Phase = phase;
            this.JobId = jobId;
            this.JobNumber = jobNumber;
            this.JobCount = jobCount;
            this.PercentDone = percentDone;
            this.FilesDone = filesDone;
            this.FileCount = fileCount;
            this.BytesDone = bytesDone;
            this.PlannedBytes = plannedBytes;
            this.Elapsed = elapsed;
        }

        /// <summary>
        /// Gets the step the call is in.
        /// </summary>
        public BatchPhase Phase { get; }

        /// <summary>
        /// Gets Databento's id of the job the step is for; <c>null</c> for a batch folder ingested on its own.
        /// </summary>
        public string JobId { get; }

        /// <summary>
        /// Gets the job's number among the call's, from 1; 0 for a batch folder ingested on its own.
        /// </summary>
        public int JobNumber { get; }

        /// <summary>
        /// Gets the jobs the call downloads, reused and new; 0 for a batch folder ingested on its own.
        /// </summary>
        public int JobCount { get; }

        /// <summary>
        /// Gets the same as <see cref="JobCount"/>, its name before 1.10.0.
        /// </summary>
        [Obsolete("Use JobCount. Jobs is removed in 2.0.0.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public int Jobs => this.JobCount;

        /// <summary>
        /// Gets how much of the step is done, from 0 to 100: Databento's own percent while it runs the job, 0 until it gives one;
        /// the bytes downloaded against the sizes Databento lists for the job's files; then the files read against the files.
        /// </summary>
        public double PercentDone { get; }

        /// <summary>
        /// Gets the files of the step done so far: downloaded, or read and saved.
        /// </summary>
        public int FilesDone { get; }

        /// <summary>
        /// Gets the files of the step: the job's files to download, or the data files to read.
        /// </summary>
        public int FileCount { get; }

        /// <summary>
        /// Gets the same as <see cref="FileCount"/>, its name before 1.10.0.
        /// </summary>
        [Obsolete("Use FileCount. Files is removed in 2.0.0.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public int Files => this.FileCount;

        /// <summary>
        /// Gets the bytes of the job's files downloaded so far; 0 outside <see cref="BatchPhase.DownloadingFiles"/>.
        /// </summary>
        public long BytesDone { get; }

        /// <summary>
        /// Gets the bytes of the job's files, as Databento lists them; 0 outside <see cref="BatchPhase.DownloadingFiles"/>.
        /// </summary>
        public long PlannedBytes { get; }

        /// <summary>
        /// Gets the time the call has spent so far.
        /// </summary>
        public TimeSpan Elapsed { get; }
    }
}
