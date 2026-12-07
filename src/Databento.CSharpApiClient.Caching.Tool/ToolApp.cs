using System;
using System.CommandLine;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Tool.Commands;

namespace Databento.CSharpApiClient.Caching.Tool
{
    /// <summary>
    /// Builds the tool's commands and runs one: each command maps to a library class's options, through the package's public API only
    /// </summary>
    internal static class ToolApp
    {
        private static readonly System.Reflection.Assembly LibraryAssembly = typeof(CachedDatabentoClient).Assembly;

        /// <summary>
        /// The first line of the help, which says whose tool this is
        /// </summary>
        public const string Description = "databento-cache: the disk cache of Databento.CSharpApiClient.Caching from the command line. Not made or endorsed by Databento.";

        /// <summary>
        /// Runs the tool
        /// </summary>
        /// <param name="args">The command line</param>
        /// <param name="context">Where the tool reads and writes</param>
        /// <param name="cancellationToken">Stops the command, as Ctrl+C does</param>
        /// <returns>The exit code, one of <see cref="ExitCode"/>'s</returns>
        public static async Task<int> RunAsync(string[] args, ToolContext context, CancellationToken cancellationToken = default)
        {
            CommonOptions common = new();
            RootCommand rootCommand = new(Description)
            {
                common.CacheRoot,
                common.Json,
                common.Quiet,
            };
            rootCommand.Subcommands.Add(CompactCommand.Create(context, common));
            rootCommand.Subcommands.Add(UnpackCommand.Create(context, common));
            rootCommand.Subcommands.Add(BackupCommand.Create(context, common));
            rootCommand.Subcommands.Add(RestoreCommand.Create(context, common));
            rootCommand.Subcommands.Add(new Command("export", "Export cached data: a range of the cache as Parquet, or a symbol's records as DBN.")
            {
                ExportParquetCommand.Create(context, common),
                ExportDbnCommand.Create(context, common),
            });
            rootCommand.Subcommands.Add(InfoCommand.Create(context, common));
            rootCommand.Subcommands.Add(VerifyCommand.Create(context, common));
            rootCommand.Subcommands.Add(ShowCommand.Create(context, common));

            ParseResult parseResult = rootCommand.Parse(args);
            InvocationConfiguration configuration = new()
            {
                Output = context.Output,
                Error = context.Error,

                // the caller's token carries Ctrl+C, and the command is waited for however long it takes to stop: the parser's own handling ends the process after 2 seconds
                ProcessTerminationTimeout = null,
            };
            if(parseResult.Errors.Count > 0)
            {
                foreach(System.CommandLine.Parsing.ParseError error in parseResult.Errors)
                {
                    context.Error.WriteLine(error.Message);
                }

                context.Error.WriteLine("Run databento-cache --help, or databento-cache <command> --help, for the arguments.");
                return ExitCode.Usage;
            }

            return await parseResult.InvokeAsync(configuration, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Runs a command's work, mapping what it throws to an exit code and a message on the error output
        /// </summary>
        /// <param name="context">Where the tool reads and writes</param>
        /// <param name="parseResult">The parsed command line</param>
        /// <param name="common">The options every command has</param>
        /// <param name="runAsync">The work, given the cache root; returns the exit code</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <param name="needsNamedRoot">Whether the root must be named, with <c>--cache-root</c> or the environment variable, not found from the folder the tool runs in</param>
        public static async Task<int> RunCommandAsync(
            ToolContext context,
            ParseResult parseResult,
            CommonOptions common,
            Func<string, Task<int>> runAsync,
            CancellationToken cancellationToken,
            bool needsNamedRoot = false)
        {
            try
            {
                string givenRoot = parseResult.GetValue(common.CacheRoot);
                if(needsNamedRoot && string.IsNullOrWhiteSpace(givenRoot) && string.IsNullOrWhiteSpace(context.EnvironmentCacheRoot))
                {
                    throw new UsageException(Invariant($"Name the cache this changes: give --cache-root, or set {CacheRootFinder.EnvironmentVariable}."));
                }

                string cacheRoot = CacheRootFinder.Find(givenRoot, context.EnvironmentCacheRoot, context.CurrentDirectory)
                    ?? throw new UsageException(
                        Invariant($"No cache root: give --cache-root, set {CacheRootFinder.EnvironmentVariable}, or run inside a cache, a folder holding its metadata.json or below one."));
                return await runAsync(cacheRoot).ConfigureAwait(false);
            }
            catch(OperationCanceledException) when(cancellationToken.IsCancellationRequested)
            {
                context.Error.WriteLine("Canceled.");
                return ExitCode.Canceled;
            }
            catch(UsageException ex)
            {
                context.Error.WriteLine(ex.Message);
                return ExitCode.Usage;
            }
            catch(ArgumentException ex)
            {
                context.Error.WriteLine(ex.Message);
                return ExitCode.Usage;
            }
            catch(InvalidOperationException ex) when(ex is not ObjectDisposedException && IsThrownByTheLibrary(ex))
            {
                // the library refuses with InvalidOperationException: a lock held, a restore in progress, a cache in use
                context.Error.WriteLine(Invariant($"Refused: {ex.Message}"));
                return ExitCode.Refused;
            }
            catch(Exception ex)
            {
                context.Error.WriteLine(Invariant($"Failed: {ex.Message}"));
                return ExitCode.Failed;
            }
        }

        /// <summary>
        /// Tells whether an exception was thrown by the library, whose <see cref="InvalidOperationException"/> is a refusal, not by the tool or the framework
        /// </summary>
        private static bool IsThrownByTheLibrary(Exception exception)
        {
            return exception.TargetSite?.DeclaringType?.Assembly == LibraryAssembly;
        }
    }
}
