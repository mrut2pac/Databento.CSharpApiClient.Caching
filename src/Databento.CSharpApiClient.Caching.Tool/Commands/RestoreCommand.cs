using System;
using System.Collections.Generic;
using System.CommandLine;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Databento.CSharpApiClient.Caching.Tool.Commands
{
    /// <summary>
    /// <c>restore</c>: puts a backup back into the cache, with <see cref="DatabentoCacheRestore"/>, once confirmed
    /// </summary>
    internal static class RestoreCommand
    {
        private const string Latest = "latest";

        public static Command Create(ToolContext context, CommonOptions common)
        {
            Argument<string> backupName = new("backup")
            {
                Description = "The backup's name, yyyyMMddTHHmmss, or latest.",
            };
            Option<string> backupFolder = BackupCommand.CreateBackupFolderOption(true, "The folder the backups are kept in.");
            Option<string> stagingFolder = new("--staging-folder")
            {
                Description = "Where the backup is unpacked and checked, on the cache root's volume. Default: <cache root>.restore-staging beside the root.",
            };
            Option<ExistingCacheFiles> existingFiles = new("--existing-files")
            {
                Description = "What happens to the files the cache holds: Keep keeps its day files, MoveAside and Delete clear the root first.",
                DefaultValueFactory = _ => ExistingCacheFiles.Keep,
            };
            Option<bool> dryRun = new("--dry-run") { Description = "Unpack and check the backup into a folder of its own, changing nothing in the cache." };
            Option<string> dryRunFolder = new("--dry-run-folder")
            {
                Description = "Where a dry run unpacks. Default: <cache root>.restore-dry-run beside the root.",
            };
            Option<bool> yes = new("--yes", "-y") { Description = "Restore without asking first." };
            Option<string[]> inUseProcesses = new("--in-use-process")
            {
                Description = "Refuse while a process of this name runs, such as the service that uses the cache. May be given more than once.",
                AllowMultipleArgumentsPerToken = false,
            };
            Option<string[]> inUseFiles = new("--in-use-file")
            {
                Description = "Refuse while this file exists, such as a lock file the application using the cache holds. May be given more than once.",
                AllowMultipleArgumentsPerToken = false,
            };

            Command command = new(
                "restore",
                "Restore the cache from a backup, named with --cache-root or DATABENTO_CACHE_ROOT. Stop whatever uses the cache first; its owner client is refused while it runs.")
            {
                backupName,
                backupFolder,
                stagingFolder,
                existingFiles,
                dryRun,
                dryRunFolder,
                yes,
                inUseProcesses,
                inUseFiles,
            };
            command.SetAction((parseResult, cancellationToken) => ToolApp.RunCommandAsync(
                context,
                parseResult,
                common,
                async cacheRoot =>
                {
                    LocalDirectoryBackupStore store = new(Path.GetFullPath(parseResult.GetValue(backupFolder), context.CurrentDirectory));
                    string name = await ResolveBackupNameAsync(store, parseResult.GetValue(backupName), cancellationToken).ConfigureAwait(false);
                    bool isDryRun = parseResult.GetValue(dryRun);
                    ExistingCacheFiles existing = parseResult.GetValue(existingFiles);
                    if(!isDryRun && !parseResult.GetValue(yes) && !Confirm(context, name, store.Location, cacheRoot, existing))
                    {
                        context.Error.WriteLine("Not restored.");
                        return ExitCode.Refused;
                    }

                    CacheRestoreOptions options = new()
                    {
                        CacheRoot = cacheRoot,
                        Store = store,
                        StagingFolder = parseResult.GetValue(stagingFolder) ?? BackupCommand.GetSiblingFolder(cacheRoot, ".restore-staging"),
                        ExistingFiles = existing,
                        DryRun = isDryRun,
                        DryRunFolder = parseResult.GetValue(dryRunFolder) ?? BackupCommand.GetSiblingFolder(cacheRoot, ".restore-dry-run"),
                        InUseChecker = InUseChecker.Create(context, parseResult.GetValue(inUseProcesses), parseResult.GetValue(inUseFiles)),
                        Progress = ErrorProgress<CacheRestoreProgress>.Create(
                            context,
                            parseResult.GetValue(common.Quiet),
                            progress => CommandText.FormatProgress(progress.PercentDone, progress.Elapsed, progress.EstimatedRemaining, progress.Phase.ToString())),
                    };
                    CacheRestoreReport report = await CommandText.RunNamingLeftStagingFolderAsync(
                            context,
                            options.StagingFolder,
                            () => new DatabentoCacheRestore(options).RestoreAsync(name, cancellationToken))
                        .ConfigureAwait(false);
                    ReportOutput.Write(context.Output, parseResult.GetValue(common.Json), report, output => WriteText(output, cacheRoot, report));
                    return ExitCode.Success;
                },
                cancellationToken,
                needsNamedRoot: true));
            return command;
        }

        private static async Task<string> ResolveBackupNameAsync(IBackupStore store, string name, CancellationToken cancellationToken)
        {
            if(!string.Equals(name, Latest, StringComparison.OrdinalIgnoreCase))
            {
                return name;
            }

            IReadOnlyList<string> names = await store.ListAsync(cancellationToken).ConfigureAwait(false);
            return names.LastOrDefault() ?? throw new UsageException(Invariant($"{store.Location} holds no backup."));
        }

        private static bool Confirm(ToolContext context, string backupName, string location, string cacheRoot, ExistingCacheFiles existing)
        {
            if(context.IsInputRedirected)
            {
                throw new UsageException("A restore asks before it changes the cache, and the input is not a console: give --yes to restore without asking, or --dry-run.");
            }

            string existingText = existing switch
            {
                ExistingCacheFiles.Keep => "its day files are kept, the rest replaced",
                ExistingCacheFiles.MoveAside => "its files are moved aside first",
                _ => "its files are deleted first",
            };
            context.Error.WriteLine(Invariant($"Restore backup {backupName} from {location} into {cacheRoot}; {existingText}."));
            context.Error.Write("Type yes to restore: ");
            return string.Equals(context.Input.ReadLine()?.Trim(), "yes", StringComparison.OrdinalIgnoreCase);
        }

        private static void WriteText(TextWriter output, string cacheRoot, CacheRestoreReport report)
        {
            output.WriteLine(Invariant($"Restore of {report.BackupName} into {cacheRoot}{(report.DryRun ? " (dry run)" : string.Empty)}:"));
            output.WriteLine(Invariant($"  {report.FileCount:N0} file(s), {ReportOutput.FormatBytes(report.TotalBytes)}"));
            output.WriteLine(Invariant($"  the files are in {report.RestoredFolder}"));
            if(report.DayFilesKept > 0 || report.FilesDeleted > 0 || report.FilesMovedAside > 0)
            {
                output.WriteLine(Invariant($"  {report.DayFilesKept:N0} day file(s) kept, {report.FilesDeleted:N0} file(s) deleted, {report.FilesMovedAside:N0} moved aside"));
            }

            if(report.MovedAsideFolder != null)
            {
                output.WriteLine(Invariant($"  moved aside into {report.MovedAsideFolder}"));
            }

            if(report.StagingFolderLeft != null)
            {
                CommandText.WriteLeftFolder(output, report.StagingFolderLeft);
            }
        }

        /// <summary>
        /// Tells the restore the cache is in use while a named process runs or a named file exists
        /// </summary>
        private sealed class InUseChecker : ICacheInUseChecker
        {
            private readonly ToolContext context;

            private readonly string[] processNames;

            private readonly string[] filePaths;

            private InUseChecker(ToolContext context, string[] processNames, string[] filePaths)
            {
                this.context = context;
                this.processNames = processNames;
                this.filePaths = filePaths;
            }

            public static InUseChecker Create(ToolContext context, string[] processNames, string[] filePaths)
            {
                processNames ??= Array.Empty<string>();
                filePaths = (filePaths ?? Array.Empty<string>()).Select(path => Path.GetFullPath(path, context.CurrentDirectory)).ToArray();
                return processNames.Length == 0 && filePaths.Length == 0 ? null : new InUseChecker(context, processNames, filePaths);
            }

            public bool IsInUse()
            {
                string running = this.processNames.FirstOrDefault(this.context.IsProcessRunning);
                if(running != null)
                {
                    this.context.Error.WriteLine(Invariant($"The process {running} is running."));
                    return true;
                }

                string existing = this.filePaths.FirstOrDefault(File.Exists);
                if(existing != null)
                {
                    this.context.Error.WriteLine(Invariant($"{existing} exists."));
                    return true;
                }

                return false;
            }
        }
    }
}
