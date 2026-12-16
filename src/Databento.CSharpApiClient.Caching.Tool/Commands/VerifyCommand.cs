using System.CommandLine;
using System.IO;
using System.Threading.Tasks;

namespace Databento.CSharpApiClient.Caching.Tool.Commands
{
    /// <summary>
    /// <c>verify</c>: reads the cache's files and reports the ones it cannot read, with <see cref="DatabentoCacheVerifier"/>
    /// </summary>
    internal static class VerifyCommand
    {
        public static Command Create(ToolContext context, CommonOptions common)
        {
            Option<string> dataset = new("--dataset") { Description = "The only dataset read, e.g. OPRA.PILLAR. Default: every dataset." };
            Option<string> schema = new("--schema") { Description = "The only schema read, e.g. cbbo-1m. Default: every schema." };
            Option<string> firstDay = new("--first-day") { Description = "The first UTC day read, yyyy-MM-dd. Default: the earliest." };
            Option<string> lastDay = new("--last-day") { Description = "The last UTC day read, yyyy-MM-dd. Default: the latest." };
            Option<bool> countsOnly = new("--counts-only")
            {
                Description = "Read only each day file's zstd header and each archive file's index, no record: fast, but a bad block is found only without it.",
            };
            Option<string> backupFolder = BackupCommand.CreateBackupFolderOption(false, "A folder of backups, each read whole and checked against its SHA-256 and its manifest too.");
            Option<int> maxParallelFolders = new("--max-parallel-folders")
            {
                Description = "How many month folders are read at once.",
                DefaultValueFactory = _ => 1,
            };

            Command command = new(
                "verify",
                "Read every file of the cache and report the ones that cannot be read or do not hold what they should. Changes nothing; refused while a restore is in progress.")
            {
                dataset,
                schema,
                firstDay,
                lastDay,
                countsOnly,
                backupFolder,
                maxParallelFolders,
            };
            command.SetAction((parseResult, cancellationToken) => ToolApp.RunCommandAsync(
                context,
                parseResult,
                common,
                async cacheRoot =>
                {
                    string folder = parseResult.GetValue(backupFolder);
                    CacheVerifierOptions options = new()
                    {
                        CacheRoot = cacheRoot,
                        Dataset = parseResult.GetValue(dataset),
                        Schema = parseResult.GetValue(schema),
                        FirstDay = CommandText.ParseOptionalDay(parseResult.GetValue(firstDay), "--first-day"),
                        LastDay = CommandText.ParseOptionalDay(parseResult.GetValue(lastDay), "--last-day"),
                        CountsOnly = parseResult.GetValue(countsOnly),
                        BackupStore = folder == null ? null : new LocalDirectoryBackupStore(Path.GetFullPath(folder, context.CurrentDirectory)),
                        MaxParallelFolders = parseResult.GetValue(maxParallelFolders),
                        Progress = ErrorProgress<CacheVerifyProgress>.Create(
                            context,
                            parseResult.GetValue(common.Quiet),
                            progress => CommandText.FormatProgress(
                                progress.PlannedFolders == 0 ? null : 100.0 * progress.FoldersChecked / progress.PlannedFolders,
                                progress.Elapsed,
                                null,
                                Invariant($"{progress.RelativeDirectory}, {progress.FailureCount:N0} failure(s) so far"))),
                    };
                    CacheVerifyReport report = await new DatabentoCacheVerifier(options).VerifyAsync(cancellationToken).ConfigureAwait(false);
                    ReportOutput.Write(context.Output, parseResult.GetValue(common.Json), report, output => WriteText(output, cacheRoot, report));
                    if(report.DayFilesChecked == 0 && report.ArchiveFilesChecked == 0 && report.BackupsChecked == 0 && !report.Canceled)
                    {
                        context.Error.WriteLine("Nothing was in scope to read: check the dataset, schema and days given.");
                    }

                    return report.Canceled ? ExitCode.Canceled : report.IsClean ? ExitCode.Success : ExitCode.PartlyFailed;
                },
                cancellationToken));
            return command;
        }

        private static void WriteText(TextWriter output, string cacheRoot, CacheVerifyReport report)
        {
            output.WriteLine(Invariant($"Verify of {cacheRoot}{(report.CountsOnly ? " (counts only)" : string.Empty)}{(report.Canceled ? ", canceled" : string.Empty)}:"));
            output.WriteLine(Invariant($"  {report.DayFilesChecked:N0} day file(s) and {report.ArchiveFilesChecked:N0} archive file(s) read"));
            if(!report.CountsOnly)
            {
                output.WriteLine(Invariant($"  {report.SymbolDaysChecked:N0} symbol-day(s), {report.RecordsChecked:N0} record(s) decoded and checked"));
            }

            if(report.BackupsChecked > 0)
            {
                output.WriteLine(Invariant($"  {report.BackupsChecked:N0} backup(s) checked against their SHA-256"));
            }

            if(report.LegacyFilesIgnored > 0)
            {
                output.WriteLine(Invariant($"  {report.LegacyFilesIgnored:N0} .json.gz file(s) ignored, as this version ignores them"));
            }

            CommandText.WriteList(output, "Failures", report.Failures, failure => Invariant($"{failure.FileKind} {failure.RelativePath}: {failure.Error}"), maxItems: 50);
            output.WriteLine(report.IsClean ? "No failures." : report.Canceled ? "Canceled before every file was read." : "Failures found.");
        }
    }
}
