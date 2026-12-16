using System;
using System.Diagnostics;
using System.IO;

namespace Databento.CSharpApiClient.Caching.Tool
{
    /// <summary>
    /// What the tool reads from and writes to outside its arguments, so a test runs it without a console: its output, its errors and progress, its input for a confirmation,
    /// the environment's cache root, the current folder, and how a process is looked up
    /// </summary>
    internal sealed class ToolContext
    {
        /// <summary>
        /// Gets or sets where reports and records go.
        /// </summary>
        public TextWriter Output { get; set; } = Console.Out;

        /// <summary>
        /// Gets or sets where errors, warnings and progress go.
        /// </summary>
        public TextWriter Error { get; set; } = Console.Error;

        /// <summary>
        /// Gets or sets where a confirmation is read from.
        /// </summary>
        public TextReader Input { get; set; } = Console.In;

        /// <summary>
        /// Gets or sets whether the input is a file or a pipe, not a person at a console, so a confirmation cannot be asked for.
        /// </summary>
        public bool IsInputRedirected { get; set; } = Console.IsInputRedirected;

        /// <summary>
        /// Gets or sets the <c>DATABENTO_CACHE_ROOT</c> environment variable's value.
        /// </summary>
        public string EnvironmentCacheRoot { get; set; } = Environment.GetEnvironmentVariable(CacheRootFinder.EnvironmentVariable);

        /// <summary>
        /// Gets or sets the folder the tool runs in.
        /// </summary>
        public string CurrentDirectory { get; set; } = Environment.CurrentDirectory;

        /// <summary>
        /// Gets or sets what tells whether a process of a name runs, for <c>restore --in-use-process</c>.
        /// </summary>
        public Func<string, bool> IsProcessRunning { get; set; } = IsAnyProcessRunning;

        /// <summary>
        /// Gets or sets the least <c>backup --max-tar-size</c> takes, 100 MiB: a split is for a cap of hundreds of MB or more, so a backup comes to a few tars, not thousands.
        /// </summary>
        public long MinMaxTarBytes { get; set; } = 100L << 20;

        private static bool IsAnyProcessRunning(string processName)
        {
            Process[] processes = Process.GetProcessesByName(processName);
            foreach(Process process in processes)
            {
                process.Dispose();
            }

            return processes.Length > 0;
        }
    }
}
