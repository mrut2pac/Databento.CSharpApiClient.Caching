namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// The step a batch call is in, told with its <see cref="BatchProgress"/>.
    /// </summary>
    public enum BatchPhase
    {
        /// <summary>
        /// Databento is running the job; told at each poll, with Databento's own percent, 0 until it gives one.
        /// </summary>
        WaitingForJob,

        /// <summary>
        /// The job's files are downloaded and checked against their SHA-256.
        /// </summary>
        DownloadingFiles,

        /// <summary>
        /// The files are read and their symbol-days saved as day files.
        /// </summary>
        SavingDayFiles,
    }
}
