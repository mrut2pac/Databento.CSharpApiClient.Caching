using System.CommandLine;
using System.IO;
using System.Threading.Tasks;

namespace Databento.CSharpApiClient.Caching.Tool.Commands
{
    /// <summary>
    /// <c>unpack</c>: writes the archive back as day files, with <see cref="DatabentoArchiveUnpacker"/>
    /// </summary>
    internal static class UnpackCommand
    {
        public static Command Create(ToolContext context, CommonOptions common)
        {
            Option<string> dataset = new("--dataset") { Description = "The only dataset unpacked, e.g. OPRA.PILLAR. Default: every dataset." };
            Option<string> schema = new("--schema") { Description = "The only schema unpacked, e.g. cbbo-1m. Default: every schema." };
            Option<string> group = new("--group") { Description = "The only group unpacked, e.g. SPXW.OPT. Default: every group." };
            Option<string> firstMonth = new("--first-month") { Description = "The first month unpacked, yyyy-MM. Default: the earliest." };
            Option<string> lastMonth = new("--last-month") { Description = "The last month unpacked, yyyy-MM. Default: the latest." };
            Option<int> maxParallelGroups = new("--max-parallel-groups")
            {
                Description = "How many group-months are unpacked at once.",
                DefaultValueFactory = _ => 1,
            };
            Option<bool> dryRun = new("--dry-run") { Description = "Measure the day files that would be written, changing nothing in the cache." };

            Command command = new("unpack", "Write the cache's archive back as day files, each read back and checked before the archive file is deleted.")
            {
                dataset,
                schema,
                group,
                firstMonth,
                lastMonth,
                maxParallelGroups,
                dryRun,
            };
            command.SetAction((parseResult, cancellationToken) => ToolApp.RunCommandAsync(
                context,
                parseResult,
                common,
                async cacheRoot =>
                {
                    ArchiveUnpackerOptions options = new()
                    {
                        CacheRoot = cacheRoot,
                        Dataset = parseResult.GetValue(dataset),
                        Schema = parseResult.GetValue(schema),
                        Group = parseResult.GetValue(group),
                        FirstMonth = CommandText.ParseOptionalMonth(parseResult.GetValue(firstMonth), "--first-month"),
                        LastMonth = CommandText.ParseOptionalMonth(parseResult.GetValue(lastMonth), "--last-month"),
                        MaxParallelGroups = parseResult.GetValue(maxParallelGroups),
                        DryRun = parseResult.GetValue(dryRun),
                        Progress = ErrorProgress<ArchiveUnpackProgress>.Create(context, parseResult.GetValue(common.Quiet), FormatProgress),
                    };
                    ArchiveUnpackReport report = await new DatabentoArchiveUnpacker(options).UnpackAsync(cancellationToken).ConfigureAwait(false);
                    ReportOutput.Write(context.Output, parseResult.GetValue(common.Json), report, output => WriteText(output, cacheRoot, report));
                    return report.Canceled ? ExitCode.Canceled : report.FailedGroups.Count > 0 ? ExitCode.PartlyFailed : ExitCode.Success;
                },
                cancellationToken));
            return command;
        }

        private static string FormatProgress(ArchiveUnpackProgress progress)
        {
            return progress.GroupEnded
                ? null
                : CommandText.FormatProgress(
                    progress.PercentDone,
                    progress.Elapsed,
                    progress.EstimatedRemaining,
                    Invariant($"group {progress.GroupNumber:N0} of {progress.PlannedGroups:N0}: {progress.RelativeDirectory} {progress.Group}"));
        }

        private static void WriteText(TextWriter output, string cacheRoot, ArchiveUnpackReport report)
        {
            output.WriteLine(Invariant($"Unpack of {cacheRoot}{(report.DryRun ? " (dry run)" : string.Empty)}{(report.Canceled ? ", canceled" : string.Empty)}:"));
            if(report.GroupsUnpacked == 0 && report.FailedGroups.Count == 0 && report.DayFilesWritten == 0 && report.DayFilesKept == 0)
            {
                output.WriteLine(report.Canceled ? "  Nothing unpacked." : "  Nothing to unpack: no archive file to unpack in scope.");
            }
            else
            {
                output.WriteLine(Invariant($"  {report.GroupsUnpacked:N0} group-month(s) unpacked, {report.ArchiveFilesDeleted:N0} archive file(s) deleted"));
                output.WriteLine(Invariant($"  {report.DayFilesWritten:N0} day file(s) written, {ReportOutput.FormatBytes(report.DayFileBytes)}; {report.DayFilesKept:N0} already there and kept"));
            }

            if(report.FreeBytes.HasValue)
            {
                output.WriteLine(Invariant($"  {ReportOutput.FormatBytes(report.FreeBytes.Value)} free on the cache's drive when the run started"));
            }

            CommandText.WriteList(output, "Failed group-months", report.FailedGroups, failure => Invariant($"{failure.GroupDisplayName}: {failure.Exception.Message}"));
            CommandText.WriteList(output, "Archive files that could not be deleted", report.FilesLeft, path => path);
        }
    }
}
