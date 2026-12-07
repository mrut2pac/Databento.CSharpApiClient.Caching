namespace Databento.CSharpApiClient.Caching.Tool
{
    /// <summary>
    /// The tool's exit codes, so a script tells each outcome apart
    /// </summary>
    internal static class ExitCode
    {
        /// <summary>
        /// The command did all it was asked, and found nothing wrong.
        /// </summary>
        public const int Success = 0;

        /// <summary>
        /// The command failed: an error the library or the file system reported.
        /// </summary>
        public const int Failed = 1;

        /// <summary>
        /// The arguments are not valid, or no cache root could be found.
        /// </summary>
        public const int Usage = 2;

        /// <summary>
        /// The library refused to start: another run holds the cache's lock, a restore is in progress, the cache is in use, or a confirmation was declined.
        /// </summary>
        public const int Refused = 3;

        /// <summary>
        /// The command ran to the end, but part of it failed: a group-month not compacted or unpacked, a file a verify could not read, a file left out of an export.
        /// </summary>
        public const int PartlyFailed = 4;

        /// <summary>
        /// <c>show</c> or <c>export dbn</c> was asked for days the cache does not hold.
        /// </summary>
        public const int NotCached = 5;

        /// <summary>
        /// The command was stopped with Ctrl+C, as a shell reports a process ended by SIGINT.
        /// </summary>
        public const int Canceled = 130;
    }
}
