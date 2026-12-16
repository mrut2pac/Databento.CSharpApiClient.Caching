using System.CommandLine;
using System.IO;
using System.Threading.Tasks;

namespace Databento.CSharpApiClient.Caching.Tool.Commands
{
    /// <summary>
    /// <c>backup</c>: the whole cache as one checked tar in a folder, or several of at most a given size, with <see cref="DatabentoCacheBackup"/>
    /// </summary>
    internal static class BackupCommand
    {
        /// <summary>
        /// Creates the option naming the backup folder, which <c>backup</c>, <c>restore</c>, <c>info</c> and <c>verify</c> share
        /// </summary>
        public static Option<string> CreateBackupFolderOption(bool required, string description)
        {
            return new Option<string>("--backup-folder")
            {
                Description = description,
                Required = required,
            };
        }

        public static Command Create(ToolContext context, CommonOptions common)
        {
            Option<string> backupFolder = CreateBackupFolderOption(true, "The folder the backups are kept in, one tar each, or its parts under --max-tar-size, with its SHA-256.");
            Option<string> stagingFolder = new("--staging-folder")
            {
                Description = "Where the tar is written and checked before it goes into the backup folder, with room for the whole cache. "
                    + "Default: <cache root>.backup-staging beside the root.",
            };
            Option<int> keepLast = new("--keep-last")
            {
                Description = "How many backups are kept; older ones are deleted once this one is in.",
                DefaultValueFactory = _ => 5,
            };
            Option<int> maxDayFiles = new("--max-day-files")
            {
                Description = "Refuse when the cache holds more day files than this, which a compaction folds into a few archive files first.",
                DefaultValueFactory = _ => 10_000,
            };
            Option<string> maxTarSize = new("--max-tar-size")
            {
                Description = "The most a tar may take, as 4000M or 4G (1024-based), at least 100M; a larger backup is split into parts under it, no file split across parts. "
                    + "Default: no limit, one tar.",
            };
            Option<bool> force = new("--force") { Description = "Back up even when the cache holds more day files than --max-day-files." };

            Command command = new("backup", "Back up the whole cache as one tar, or parts under --max-tar-size, checked against the cache before it is kept.")
            {
                backupFolder,
                stagingFolder,
                keepLast,
                maxDayFiles,
                maxTarSize,
                force,
            };
            command.SetAction((parseResult, cancellationToken) => ToolApp.RunCommandAsync(
                context,
                parseResult,
                common,
                async cacheRoot =>
                {
                    CacheBackupOptions options = new()
                    {
                        CacheRoot = cacheRoot,
                        Store = new LocalDirectoryBackupStore(Path.GetFullPath(parseResult.GetValue(backupFolder), context.CurrentDirectory)),
                        StagingFolder = parseResult.GetValue(stagingFolder) ?? GetSiblingFolder(cacheRoot, ".backup-staging"),
                        Retention = BackupRetention.KeepLast(parseResult.GetValue(keepLast)),
                        MaxBackupDayFiles = parseResult.GetValue(maxDayFiles),
                        MaxTarBytes = CommandText.ParseOptionalByteSize(parseResult.GetValue(maxTarSize), "--max-tar-size", context.MinMaxTarBytes),
                        Progress = ErrorProgress<CacheBackupProgress>.Create(
                            context,
                            parseResult.GetValue(common.Quiet),
                            progress => CommandText.FormatProgress(progress.PercentDone, progress.Elapsed, progress.EstimatedRemaining, progress.Phase.ToString())),
                    };
                    CacheBackupReport report = await CommandText.RunNamingLeftStagingFolderAsync(
                            context,
                            options.StagingFolder,
                            () => new DatabentoCacheBackup(options).BackUpAsync(parseResult.GetValue(force), cancellationToken))
                        .ConfigureAwait(false);
                    ReportOutput.Write(context.Output, parseResult.GetValue(common.Json), report, output => WriteText(output, cacheRoot, report));
                    return ExitCode.Success;
                },
                cancellationToken));
            return command;
        }

        /// <summary>
        /// Gets a folder beside the cache root, named after it: on the root's volume, and neither holding it nor inside it, as the library's staging folders must be
        /// </summary>
        public static string GetSiblingFolder(string cacheRoot, string suffix)
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(cacheRoot)) + suffix;
        }

        private static void WriteText(TextWriter output, string cacheRoot, CacheBackupReport report)
        {
            output.WriteLine(Invariant($"Backup {report.Name} of {cacheRoot}:"));
            output.WriteLine(Invariant($"  {report.FileCount:N0} file(s), {ReportOutput.FormatBytes(report.TotalBytes)}, {report.DayFileCount:N0} of them day files"));
            if(report.PartCount > 1)
            {
                output.WriteLine(Invariant($"  split into {report.PartCount:N0} tars"));
            }
            if(report.OldBackupsDeleted > 0)
            {
                output.WriteLine(Invariant($"  {report.OldBackupsDeleted:N0} older backup(s) deleted"));
            }

            if(report.StagingFolderLeft != null)
            {
                CommandText.WriteLeftFolder(output, report.StagingFolderLeft);
            }
        }
    }
}
