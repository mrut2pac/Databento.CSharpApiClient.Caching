using System.CommandLine;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Databento.CSharpApiClient.Caching.Tool.Commands
{
    /// <summary>
    /// <c>compact</c>: folds day files into the archive, with <see cref="DatabentoArchiveCompactor"/>
    /// </summary>
    internal static class CompactCommand
    {
        public static Command Create(ToolContext context, CommonOptions common)
        {
            Option<CompactionMode> mode = new("--mode")
            {
                Description = "Auto chooses a delta or a full rebuild for each group; Full and Delta force one; Rebuild rewrites every archive file.",
                DefaultValueFactory = _ => CompactionMode.Auto,
            };
            Option<ArchiveFormat?> archiveFormat = new("--archive-format")
            {
                Description = "The format of the files written: Parquet or DbnPack. Default: the cache's own, as its metadata.json records it.",
            };
            Option<int> minDayAgeDays = new("--min-day-age-days")
            {
                Description = "Leave out the day files of the last N days, which may still be downloaded again.",
            };
            Option<ArchiveVerification> verification = new("--verification")
            {
                Description = "How each file written is read back before what it replaces is deleted.",
                DefaultValueFactory = _ => ArchiveVerification.RecordsOrBlocks,
            };
            Option<int> maxParallelGroups = new("--max-parallel-groups")
            {
                Description = "How many groups are compacted at once.",
                DefaultValueFactory = _ => 1,
            };
            Option<bool> dryRun = new("--dry-run")
            {
                Description = "Write and verify the new files into a folder of their own, changing nothing in the cache.",
            };
            Option<string> dryRunFolder = new("--dry-run-folder")
            {
                Description = "Where a dry run writes. Default: <cache root>.compact-dry-run beside the root.",
            };

            Command command = new("compact", "Fold the cache's day files into its archive files, checked before the day files are deleted.")
            {
                mode,
                archiveFormat,
                minDayAgeDays,
                verification,
                maxParallelGroups,
                dryRun,
                dryRunFolder,
            };
            command.SetAction((parseResult, cancellationToken) => ToolApp.RunCommandAsync(
                context,
                parseResult,
                common,
                async cacheRoot =>
                {
                    ArchiveCompactorOptions options = new()
                    {
                        CacheRoot = cacheRoot,
                        CompactionMode = parseResult.GetValue(mode),
                        ArchiveFormat = parseResult.GetValue(archiveFormat),
                        MinDayAgeDays = parseResult.GetValue(minDayAgeDays),
                        Verification = parseResult.GetValue(verification),
                        MaxParallelGroups = parseResult.GetValue(maxParallelGroups),
                        DryRun = parseResult.GetValue(dryRun),
                        DryRunFolder = parseResult.GetValue(dryRunFolder) ?? BackupCommand.GetSiblingFolder(cacheRoot, ".compact-dry-run"),
                        Progress = ErrorProgress<ArchiveCompactionProgress>.Create(context, parseResult.GetValue(common.Quiet), FormatProgress),
                    };
                    ArchiveCompactionReport report = await new DatabentoArchiveCompactor(options).CompactAsync(cancellationToken).ConfigureAwait(false);
                    ReportOutput.Write(context.Output, parseResult.GetValue(common.Json), report, output => WriteText(output, cacheRoot, options.DryRunFolder, report));
                    return report.Canceled ? ExitCode.Canceled : report.FailedGroups.Count > 0 || report.UnreadableDayFiles.Count > 0 ? ExitCode.PartlyFailed : ExitCode.Success;
                },
                cancellationToken));
            return command;
        }

        private static string FormatProgress(ArchiveCompactionProgress progress)
        {
            return progress.GroupEnded
                ? null
                : CommandText.FormatProgress(
                    progress.PercentDone,
                    progress.Elapsed,
                    progress.EstimatedRemaining,
                    Invariant($"group {progress.GroupNumber:N0} of {progress.PlannedGroups:N0}: {progress.RelativeDirectory} {progress.Group}, {progress.DayFileCount:N0} day file(s)"));
        }

        private static void WriteText(TextWriter output, string cacheRoot, string dryRunFolder, ArchiveCompactionReport report)
        {
            output.WriteLine(Invariant($"Compaction of {cacheRoot}{(report.DryRun ? " (dry run)" : string.Empty)}{(report.Canceled ? ", canceled" : string.Empty)}:"));
            bool changedFiles = report.GroupsCompacted > 0 || report.DayFilesDeleted > 0 || report.DeltasFolded > 0 || report.FailedGroups.Count > 0 || report.FilesLeft.Count > 0;
            bool heldBack = report.DayFilesTooRecent > 0 || report.UnreadableDayFiles.Count > 0 || report.Canceled;
            if(!changedFiles)
            {
                // a run that held files back, could not read them or was stopped did not find nothing to do
                output.WriteLine(heldBack ? "  Nothing compacted." : "  Nothing to compact: no day file to archive.");
            }
            else
            {
                output.WriteLine(Invariant($"  {report.GroupsCompacted:N0} group(s) compacted: {report.FullFilesWritten:N0} full file(s) and {report.DeltasWritten:N0} delta(s) written"));
                output.WriteLine(Invariant($"  {report.DayFilesAbsorbed:N0} day file(s) absorbed, {report.DayFilesDeleted:N0} deleted; {report.SymbolDaysWritten:N0} symbol-day(s) written"));
                if(report.GroupsCompacted > 0)
                {
                    output.WriteLine(Invariant($"  the files replaced took {ReportOutput.FormatBytes(report.BytesBefore)}; the files written take {ReportOutput.FormatBytes(report.BytesAfter)}"));
                }

                if(report.DayFilesMatchingArchive > 0 || report.EmptyDayFilesDropped > 0)
                {
                    output.WriteLine(Invariant(
                        $"  {report.DayFilesMatchingArchive:N0} day file(s) that held what the archive serves and {report.EmptyDayFilesDropped:N0} empty one(s) deleted, not archived"));
                }
            }

            if(report.DayFilesTooRecent > 0)
            {
                output.WriteLine(Invariant($"  {report.DayFilesTooRecent:N0} day file(s) left as too recent"));
            }

            CommandText.WriteList(output, "Failed groups", report.FailedGroups, failure => Invariant($"{failure.GroupDisplayName}: {failure.Exception.Message}"));
            CommandText.WriteList(output, "Unreadable day files, left out", report.UnreadableDayFiles, file => Invariant($"{file.RelativePath}: {file.Error}"));
            CommandText.WriteList(output, "Suspect day files, archived", report.SuspectDayFiles, file => Invariant($"{file.RelativePath}: {file.Reason}"));
            CommandText.WriteList(output, "Files that could not be deleted", report.FilesLeft, path => path);
            if(report.DryRunFolderLeft != null)
            {
                CommandText.WriteLeftFolder(output, report.DryRunFolderLeft);
            }
            else if(report.DryRun && report.Canceled)
            {
                output.WriteLine("The dry run's files were deleted, as it was canceled.");
            }
            else if(report.DryRun && Directory.Exists(dryRunFolder))
            {
                // a dry run that finishes keeps its files, for the user to look at and delete
                output.WriteLine(Invariant($"The dry run's files are in {dryRunFolder}, {CommandText.DescribeFolderFiles(dryRunFolder)}, kept for you to look at or delete."));
            }
        }
    }
}
