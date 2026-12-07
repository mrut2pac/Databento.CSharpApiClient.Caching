using System.CommandLine;
using System.IO;
using System.Threading.Tasks;

namespace Databento.CSharpApiClient.Caching.Tool.Commands
{
    /// <summary>
    /// <c>export parquet</c>: a range of the cache as a Parquet dataset in Hive partition folders, with <see cref="DatabentoCacheExport"/>
    /// </summary>
    internal static class ExportParquetCommand
    {
        public static Command Create(ToolContext context, CommonOptions common)
        {
            Option<string> output = new("--output", "-o")
            {
                Description = "The folder the export's folder is written under; created when missing.",
                Required = true,
            };
            Option<OutputDirectoryMode> outputMode = new("--output-mode")
            {
                Description = "Timestamped writes a new folder each run; Fixed replaces the one of the same label.",
                DefaultValueFactory = _ => OutputDirectoryMode.Timestamped,
            };
            Option<string> label = new("--label") { Description = "The name of the export's folder, or its start with --output-mode Timestamped." };
            Option<string[]> datasets = new("--dataset") { Description = "A dataset exported, e.g. OPRA.PILLAR; may be given more than once. Default: every dataset." };
            Option<string[]> schemas = new("--schema") { Description = "A schema exported, e.g. cbbo-1m; may be given more than once. Default: every schema." };
            Option<string[]> groups = new("--group") { Description = "A group exported, e.g. SPXW.OPT; may be given more than once. Default: every group." };
            Option<string> firstDay = new("--first-day") { Description = "The first UTC day exported, yyyy-MM-dd. Default: the earliest." };
            Option<string> lastDay = new("--last-day") { Description = "The last UTC day exported, yyyy-MM-dd. Default: the latest." };
            Option<ExportPartitioning> partitioning = new("--partitioning")
            {
                Description = "A Parquet file for each group and Month, or for each Day.",
                DefaultValueFactory = _ => ExportPartitioning.Month,
            };
            Option<ExportCompression> compression = new("--compression")
            {
                Description = "The Parquet files' compression.",
                DefaultValueFactory = _ => ExportCompression.Zstd,
            };

            Command command = new("parquet", "Export a range of the cache as a Parquet dataset in Hive partition folders, for DuckDB, Spark or pandas. Changes nothing in the cache.")
            {
                output,
                outputMode,
                label,
                datasets,
                schemas,
                groups,
                firstDay,
                lastDay,
                partitioning,
                compression,
            };
            command.SetAction((parseResult, cancellationToken) => ToolApp.RunCommandAsync(
                context,
                parseResult,
                common,
                async cacheRoot =>
                {
                    // the library refuses a parent folder that does not exist; on a command line, naming it is asking for it
                    string parentDirectory = Path.GetFullPath(parseResult.GetValue(output), context.CurrentDirectory);
                    Directory.CreateDirectory(parentDirectory);
                    CacheExportOptions options = new()
                    {
                        CacheRoot = cacheRoot,
                        ParentDirectory = parentDirectory,
                        OutputDirectoryMode = parseResult.GetValue(outputMode),
                        Label = parseResult.GetValue(label),
                        Datasets = parseResult.GetValue(datasets) ?? System.Array.Empty<string>(),
                        Schemas = parseResult.GetValue(schemas) ?? System.Array.Empty<string>(),
                        Groups = parseResult.GetValue(groups) ?? System.Array.Empty<string>(),
                        FirstDay = CommandText.ParseOptionalDay(parseResult.GetValue(firstDay), "--first-day"),
                        LastDay = CommandText.ParseOptionalDay(parseResult.GetValue(lastDay), "--last-day"),
                        Partitioning = parseResult.GetValue(partitioning),
                        Compression = parseResult.GetValue(compression),
                        Progress = ErrorProgress<CacheExportProgress>.Create(
                            context,
                            parseResult.GetValue(common.Quiet),
                            progress => CommandText.FormatProgress(
                                progress.PercentDone,
                                progress.Elapsed,
                                progress.EstimatedRemaining,
                                Invariant($"group-month {progress.GroupMonthNumber:N0} of {progress.PlannedGroupMonths:N0}: ")
                                    + Invariant($"{progress.Dataset} {progress.Schema} {progress.Group} {progress.Year}-{progress.Month:00}"))),
                    };
                    CacheExportReport report = await new DatabentoCacheExport(options).ExportAsync(cancellationToken).ConfigureAwait(false);
                    ReportOutput.Write(context.Output, parseResult.GetValue(common.Json), report, writer => WriteText(writer, report));
                    return report.LeftOutFiles.Count > 0 ? ExitCode.PartlyFailed : ExitCode.Success;
                },
                cancellationToken));
            return command;
        }

        private static void WriteText(TextWriter output, CacheExportReport report)
        {
            output.WriteLine(Invariant($"Export into {report.ExportDirectory}:"));
            output.WriteLine(Invariant($"  {report.FilesWritten.Count:N0} file(s), {ReportOutput.FormatBytes(report.BytesWritten)}: ")
                + Invariant($"{report.SymbolDaysWritten:N0} symbol-day(s), {report.RowsWritten:N0} row(s)"));
            output.WriteLine(Invariant($"  took {CommandText.FormatDuration(report.Elapsed)}"));
            CommandText.WriteList(output, "Files left out", report.LeftOutFiles, file => Invariant($"{file.RelativePath}: {file.Reason}"));
        }
    }
}
