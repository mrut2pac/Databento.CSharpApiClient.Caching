using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Tool;

namespace Databento.CSharpApiClient.Caching.UnitTests.Tool
{
    /// <summary>
    /// One run of the tool in the test's process: its exit code and what it wrote to its output and its error output
    /// </summary>
    internal sealed class ToolRun
    {
        private ToolRun(int exitCode, string output, string error)
        {
            this.ExitCode = exitCode;
            this.Output = output;
            this.Error = error;
        }

        public int ExitCode { get; }

        public string Output { get; }

        public string Error { get; }

        /// <summary>
        /// Runs the tool in a folder, with no <c>DATABENTO_CACHE_ROOT</c> and an input that is not a console unless one is typed
        /// </summary>
        /// <param name="currentDirectory">The folder it runs in</param>
        /// <param name="args">The command line</param>
        /// <param name="typed">What a person types at the console, or <c>null</c> for an input that is not a console</param>
        /// <param name="cancellationToken">Stops the command, as Ctrl+C does</param>
        /// <param name="minMaxTarBytes">The least <c>backup --max-tar-size</c> takes; 1 MiB by default, so a test splits a small cache</param>
        public static async Task<ToolRun> RunAsync(string currentDirectory, string[] args, string typed = null, CancellationToken cancellationToken = default, long minMaxTarBytes = 1L << 20)
        {
            using(StringWriter output = new())
            using(StringWriter error = new())
            {
                ToolContext context = new()
                {
                    Output = output,
                    Error = error,
                    Input = new StringReader(typed ?? string.Empty),
                    IsInputRedirected = typed == null,
                    EnvironmentCacheRoot = null,
                    CurrentDirectory = currentDirectory,
                    IsProcessRunning = name => name == "running-service",
                    MinMaxTarBytes = minMaxTarBytes,
                };
                int exitCode = await ToolApp.RunAsync(args, context, cancellationToken);
                return new ToolRun(exitCode, output.ToString(), error.ToString());
            }
        }

        public override string ToString()
        {
            return Invariant($"exit {this.ExitCode}\n{this.Output}\n{this.Error}");
        }
    }
}
