using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Databento.CSharpApiClient.Caching.Cache
{
    /// <summary>
    /// Opens and reads a cache file that another handle may hold without sharing it: an antivirus scan of a file just written, an indexer,
    /// a backup, a copy, or the library's own restore, which probes each archive file with an open that shares nothing. Such a hold is
    /// usually brief, so a refused open is tried again a few times, over 750 ms in all, and the refusal thrown once the tries run out,
    /// never taken for a broken or missing file.
    /// </summary>
    internal static class HeldFileRetry
    {
        /// <summary>
        /// The waits before each further try
        /// </summary>
        internal static readonly IReadOnlyList<TimeSpan> RetryWaits = Array.AsReadOnly(
            new[] { TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(400) });

        /// <summary>
        /// Windows' HRESULT for a file another handle opened without sharing what this one asks for
        /// </summary>
        private const int SharingViolationHResult = unchecked((int)0x80070020);

        /// <summary>
        /// Windows' HRESULT for a range of a file another handle locked
        /// </summary>
        private const int LockViolationHResult = unchecked((int)0x80070021);

        /// <summary>
        /// <c>EWOULDBLOCK</c> on Linux: .NET emulates file sharing elsewhere with <c>flock</c>, and gives its errno as the HResult
        /// </summary>
        private const int LinuxWouldBlock = 11;

        /// <summary>
        /// <c>EWOULDBLOCK</c> on macOS and the BSDs
        /// </summary>
        private const int BsdWouldBlock = 35;

        /// <summary>
        /// Tells whether an open or read was refused because another handle holds the file, of this process or another, rather than
        /// because the file is gone or broken
        /// </summary>
        /// <param name="ex">The failure</param>
        /// <returns><c>true</c> for a sharing or lock violation</returns>
        public static bool IsSharingViolation(Exception ex)
        {
            if(ex is not IOException || ex is FileNotFoundException || ex is DirectoryNotFoundException)
            {
                return false;
            }

            if(OperatingSystem.IsWindows())
            {
                return ex.HResult is SharingViolationHResult or LockViolationHResult;
            }

            return ex.HResult == (OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() || OperatingSystem.IsFreeBSD() ? BsdWouldBlock : LinuxWouldBlock);
        }

        /// <summary>
        /// Runs an open, or an open and read, trying it again from the start while another handle holds the file
        /// </summary>
        /// <typeparam name="T">What the call gives</typeparam>
        /// <param name="open">Opens the file, and reads it if it is to; called again after each refusal</param>
        /// <param name="clock">The clock the waits go by; <c>null</c> for the system's</param>
        /// <param name="cancellationToken">Cancellation token, which also ends a wait</param>
        /// <returns>What the call gave</returns>
        /// <exception cref="IOException">The file is still held after the last try, or the call failed otherwise</exception>
        /// <exception cref="OperationCanceledException">The token was cancelled during a wait</exception>
        public static async Task<T> RunAsync<T>(Func<Task<T>> open, TimeProvider clock, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(open);
            clock ??= TimeProvider.System;
            for(int attempt = 0; ; ++attempt)
            {
                try
                {
                    return await open().ConfigureAwait(false);
                }
                catch(IOException ex) when(attempt < RetryWaits.Count && IsSharingViolation(ex))
                {
                    await Task.Delay(RetryWaits[attempt], clock, cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }
}
