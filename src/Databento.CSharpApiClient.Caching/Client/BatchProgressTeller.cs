using System;

namespace Databento.CSharpApiClient.Caching.Client
{
    /// <summary>
    /// Tells a batch call's progress, when a handler is set: each job's waits, its downloads, about a hundred times over their bytes, and the files its saving reads.
    /// A handler that throws loses its report.
    /// </summary>
    internal sealed class BatchProgressTeller
    {
        private readonly IProgress<BatchProgress> progress;

        private readonly TimeProvider clock;

        private readonly long startTimestamp;

        private readonly int jobCount;

        private string jobId;

        private int jobNumber;

        private BatchPhase phase;

        private int fileCount;

        private int filesDone;

        private long plannedBytes;

        private long bytesDone;

        private long nextReportAtBytes;

        /// <param name="progress">The handler, or <c>null</c> to tell nothing</param>
        /// <param name="clock">The clock of the call's elapsed time</param>
        /// <param name="jobCount">The jobs the call downloads; 0 for a folder ingested on its own</param>
        public BatchProgressTeller(IProgress<BatchProgress> progress, TimeProvider clock, int jobCount)
        {
            this.progress = progress;
            this.clock = clock;
            this.startTimestamp = clock.GetTimestamp();
            this.jobCount = jobCount;
        }

        /// <summary>
        /// Starts the steps of the next job
        /// </summary>
        public void StartJob(string id, int number)
        {
            this.jobId = id;
            this.jobNumber = number;
        }

        /// <summary>
        /// Tells a poll of the job Databento is running
        /// </summary>
        /// <param name="databentoPercent">Databento's own percent of the job, or <c>null</c> when it gives none, told as 0</param>
        public void ReportWaiting(double? databentoPercent)
        {
            this.phase = BatchPhase.WaitingForJob;
            this.fileCount = 0;
            this.filesDone = 0;
            this.plannedBytes = 0;
            this.bytesDone = 0;
            this.ReportIgnoringErrors(databentoPercent ?? 0);
        }

        /// <summary>
        /// Tells the job's download starting
        /// </summary>
        public void StartDownload(int fileCount, long plannedBytes)
        {
            this.phase = BatchPhase.DownloadingFiles;
            this.fileCount = fileCount;
            this.filesDone = 0;
            this.plannedBytes = plannedBytes;
            this.bytesDone = 0;
            this.nextReportAtBytes = Math.Max(1, plannedBytes / 100);
            this.ReportIgnoringErrors(this.DownloadPercent());
        }

        /// <summary>
        /// Counts bytes downloaded, telling each hundredth of the job's bytes
        /// </summary>
        public void CountBytesDownloaded(int downloadedBytes)
        {
            this.bytesDone += downloadedBytes;
            if(this.progress != null && this.plannedBytes > 0 && this.bytesDone >= this.nextReportAtBytes)
            {
                this.nextReportAtBytes = (this.bytesDone / Math.Max(1, this.plannedBytes / 100) + 1) * Math.Max(1, this.plannedBytes / 100);
                this.ReportIgnoringErrors(this.DownloadPercent());
            }
        }

        /// <summary>
        /// Counts a file downloaded and checked
        /// </summary>
        public void CountFileDownloaded()
        {
            ++this.filesDone;
            this.ReportIgnoringErrors(this.DownloadPercent());
        }

        /// <summary>
        /// Tells the saving of the day files starting
        /// </summary>
        public void StartSaving(int fileCount)
        {
            this.phase = BatchPhase.SavingDayFiles;
            this.fileCount = fileCount;
            this.filesDone = 0;
            this.plannedBytes = 0;
            this.bytesDone = 0;
            this.ReportIgnoringErrors(this.FilesPercent());
        }

        /// <summary>
        /// Counts a data file read
        /// </summary>
        public void CountFileRead()
        {
            ++this.filesDone;
            this.ReportIgnoringErrors(this.FilesPercent());
        }

        private double DownloadPercent()
        {
            return this.plannedBytes > 0 ? Math.Min(100, 100.0 * this.bytesDone / this.plannedBytes) : this.FilesPercent();
        }

        private double FilesPercent()
        {
            return this.fileCount > 0 ? 100.0 * this.filesDone / this.fileCount : 100;
        }

        private void ReportIgnoringErrors(double percentDone)
        {
            if(this.progress == null)
            {
                return;
            }

            try
            {
                this.progress.Report(
                    new BatchProgress(
                        this.phase,
                        this.jobId,
                        this.jobNumber,
                        this.jobCount,
                        percentDone,
                        this.filesDone,
                        this.fileCount,
                        this.bytesDone,
                        this.plannedBytes,
                        this.clock.GetElapsedTime(this.startTimestamp)));
            }
            catch(Exception)
            {
                // progress is only diagnostic: a failing handler must not stop the call
            }
        }
    }
}
