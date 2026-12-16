using System;
using System.Runtime.ExceptionServices;
using System.CommandLine;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Databento.CSharpApiClient.Caching.Tool.Commands
{
    /// <summary>
    /// <c>info</c>: what a cache holds and what state it is in, with <see cref="DatabentoCacheInfo"/>. As text, each schema is written as soon as its last month folder is
    /// read, and the cache's format, state and total once the whole cache is; progress goes to the error output.
    /// </summary>
    internal static class InfoCommand
    {
        /// <summary>
        /// The line written after each schema's block
        /// </summary>
        internal static readonly string SchemaSeparator = new('-', 80);

        public static Command Create(ToolContext context, CommonOptions common)
        {
            Option<string> backupFolder = BackupCommand.CreateBackupFolderOption(false, "A folder of backups to list too.");
            Command command = new("info", "Show what the cache holds and what state it is in, from file names and archive indexes. Takes no lock and changes nothing.")
            {
                backupFolder,
            };
            command.SetAction((parseResult, cancellationToken) => ToolApp.RunCommandAsync(
                context,
                parseResult,
                common,
                async cacheRoot =>
                {
                    string folder = parseResult.GetValue(backupFolder);
                    IBackupStore store = folder == null ? null : new LocalDirectoryBackupStore(Path.GetFullPath(folder, context.CurrentDirectory));
                    bool json = parseResult.GetValue(common.Json);
                    if(!json)
                    {
                        context.Output.WriteLine(Invariant($"Cache {cacheRoot}"));
                    }

                    InfoProgress progress = new(context, parseResult.GetValue(common.Quiet), json);
                    CacheInfoReport report = await DatabentoCacheInfo.ReadAsync(cacheRoot, store, progress, cancellationToken).ConfigureAwait(false);
                    progress.ThrowIfWriteFailed();
                    ReportOutput.Write(context.Output, json, report, output => WriteRest(output, report));
                    return ExitCode.Success;
                },
                cancellationToken));
            return command;
        }

        private static void WriteSchema(TextWriter output, CacheSchemaInfo schema)
        {
            output.WriteLine();
            string days = schema.FirstDay.HasValue ? Invariant($"{schema.FirstDay:yyyy-MM-dd} to {schema.LastDay:yyyy-MM-dd}") : "no days";
            output.WriteLine(Invariant($"{schema.Dataset} {schema.Schema}: {schema.SymbolCount:N0} symbol(s), {schema.SymbolDayCount:N0} symbol-day(s), {days}"));
            output.WriteLine(Invariant($"  {schema.DayFileCount:N0} day file(s), {ReportOutput.FormatBytes(schema.DayFileBytes)}"));
            string formats = schema.ArchiveFormats.Count == 0 ? string.Empty : Invariant($" ({string.Join(", ", schema.ArchiveFormats)})");
            output.WriteLine(Invariant($"  {schema.ArchiveFileCount:N0} archive file(s){formats}, {ReportOutput.FormatBytes(schema.ArchiveFileBytes)}"));
            if(schema.LegacyFileCount > 0)
            {
                output.WriteLine(Invariant($"  {schema.LegacyFileCount:N0} .json.gz file(s), which this version ignores"));
            }

            if(schema.TemporaryFileCount > 0)
            {
                output.WriteLine(Invariant($"  {schema.TemporaryFileCount:N0} temporary file(s), which the next compaction deletes"));
            }

            CommandText.WriteList(output, "  Archive files whose index could not be read", schema.UnreadableArchiveFiles, line => line);

            // sets the block apart from the progress lines a console shows around it
            output.WriteLine(SchemaSeparator);
        }

        /// <summary>
        /// Writes what follows the schemas, which were written as they completed: the cache's format and state, the total and the backups
        /// </summary>
        private static void WriteRest(TextWriter output, CacheInfoReport report)
        {
            output.WriteLine();
            if(report.MetadataError != null)
            {
                output.WriteLine(Invariant($"metadata.json not readable by this version: {report.MetadataError}"));
            }
            else if(!report.HasMetadata)
            {
                output.WriteLine("No metadata.json: nothing has been saved into it yet");
            }
            else
            {
                output.WriteLine(Invariant($"Cache format version {report.FormatVersion}, {report.DayCutoff} days, archive format {report.ArchiveFormat}"));
            }

            if(report.IsRestoreInProgress)
            {
                output.WriteLine(Invariant($"RESTORE IN PROGRESS, or stopped before it finished: {report.RestoreMarkerText}"));
            }

            if(report.OwnerLockFileExists)
            {
                output.WriteLine("owner.lock is there: an owner client has the cache open, or on Linux one was killed");
            }

            if(report.CacheLockFileExists)
            {
                output.WriteLine("cache.lock is there: a compaction, backup, restore, unpack or verify runs, or on Linux one was killed");
            }

            if(report.Schemas.Count > 0)
            {
                output.WriteLine();
                long totalBytes = report.Schemas.Sum(schema => schema.DayFileBytes + schema.ArchiveFileBytes);
                output.WriteLine(Invariant($"Total {ReportOutput.FormatBytes(totalBytes)}"));
            }

            if(report.Backups != null)
            {
                output.WriteLine();
                CommandText.WriteList(
                    output,
                    "Backups",
                    report.Backups,
                    backup => Invariant($"{backup.Name}  {(backup.TarBytes.HasValue ? ReportOutput.FormatBytes(backup.TarBytes.Value) : "size unknown")}")
                        + (backup.PartCount > 1 ? Invariant($" in {backup.PartCount:N0} parts") : string.Empty),
                    maxItems: 50);
                if(report.Backups.Count == 0)
                {
                    output.WriteLine("No backups.");
                }
            }
        }

        /// <summary>
        /// Writes each schema to the output as it completes, as text, and a progress line to the error output each time the whole percent of month folders read
        /// changes, unless quiet. The library calls it one folder after another and ignores what it throws, so a failed schema write is kept and thrown after the read.
        /// </summary>
        private sealed class InfoProgress : IProgress<CacheInfoProgress>
        {
            private readonly ToolContext context;

            private readonly IProgress<CacheInfoProgress> lines;

            private readonly bool json;

            private int lastPercent = -1;

            private Exception writeError;

            public InfoProgress(ToolContext context, bool quiet, bool json)
            {
                this.context = context;
                this.json = json;
                this.lines = ErrorProgress<CacheInfoProgress>.Create(
                    context,
                    quiet,
                    progress => CommandText.FormatProgress(
                        100.0 * progress.FoldersRead / progress.PlannedFolders,
                        progress.Elapsed,
                        null,
                        progress.RelativeDirectory));
            }

            public void Report(CacheInfoProgress value)
            {
                if(!this.json && value.CompletedSchema != null && this.writeError == null)
                {
                    try
                    {
                        WriteSchema(this.context.Output, value.CompletedSchema);
                    }
                    catch(Exception ex)
                    {
                        this.writeError = ex;
                    }
                }

                int percent = 100 * value.FoldersRead / value.PlannedFolders;
                if(percent != this.lastPercent)
                {
                    this.lastPercent = percent;
                    this.lines?.Report(value);
                }
            }

            /// <summary>
            /// Throws what a schema's write threw, so a report is never left short without an error
            /// </summary>
            public void ThrowIfWriteFailed()
            {
                if(this.writeError != null)
                {
                    ExceptionDispatchInfo.Capture(this.writeError).Throw();
                }
            }
        }
    }
}
