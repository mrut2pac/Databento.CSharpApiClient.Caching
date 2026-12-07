using System;
using System.CommandLine;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.DataModel;

namespace Databento.CSharpApiClient.Caching.Tool.Commands
{
    /// <summary>
    /// <c>show</c>: a symbol's cached records, read the way the cached client reads them, from its day file, else the archive, through an offline client:
    /// it never downloads, needs no API key and takes no lock
    /// </summary>
    internal static class ShowCommand
    {
        public static Command Create(ToolContext context, CommonOptions common)
        {
            CachedRecordQuery.Arguments queryArguments = new();
            Option<bool> csv = new("--csv") { Description = "Write CSV with a header, the JSON fields as columns, each level's numbered as dbn writes them." };
            Option<bool> mapSymbols = new("--map-symbols", "-s") { Description = "Add each record's raw symbol, in a symbol field." };
            Option<string> outputPath = new("--output", "-o") { Description = "Write to this file instead of the output." };
            Option<bool> force = new("--force", "-f") { Description = "Replace the --output file when it exists." };
            Option<long?> limit = new("--limit") { Description = "Write at most this many records." };

            Command command = new(
                "show",
                "Print a symbol's cached records as JSON lines (--json, the default) or CSV (--csv), with ISO 8601 times and decimal prices. Reads only the cache: never downloads, needs no key.")
            {
                csv,
                mapSymbols,
                outputPath,
                force,
                limit,
            };
            queryArguments.AddTo(command);
            command.SetAction((parseResult, cancellationToken) => ToolApp.RunCommandAsync(
                context,
                parseResult,
                common,
                async cacheRoot =>
                {
                    if(parseResult.GetValue(csv) && parseResult.GetValue(common.Json))
                    {
                        throw new UsageException("Give --json or --csv, not both.");
                    }

                    long? maxRecords = parseResult.GetValue(limit);
                    if(maxRecords < 0)
                    {
                        throw new UsageException("--limit must be 0 or more.");
                    }

                    CachedRecordQuery query = queryArguments.Parse(parseResult);
                    IRecord[] records = await query.ReadAsync(cacheRoot, context.Error, cancellationToken).ConfigureAwait(false);
                    if(records == null)
                    {
                        return ExitCode.NotCached;
                    }

                    string path = parseResult.GetValue(outputPath);
                    if(path == null)
                    {
                        WriteRecords(context.Output, records, parseResult.GetValue(csv), parseResult.GetValue(mapSymbols), maxRecords, cancellationToken);
                        return ExitCode.Success;
                    }

                    await CachedRecordQuery.WriteOutputFileAsync(
                        context,
                        path,
                        parseResult.GetValue(force),
                        async fileStream =>
                        {
                            StreamWriter fileWriter = new(fileStream, new UTF8Encoding(false));
                            await using(fileWriter.ConfigureAwait(false))
                            {
                                WriteRecords(fileWriter, records, parseResult.GetValue(csv), parseResult.GetValue(mapSymbols), maxRecords, cancellationToken);
                            }
                        }).ConfigureAwait(false);

                    return ExitCode.Success;
                },
                cancellationToken));
            return command;
        }

        private static void WriteRecords(TextWriter output, IRecord[] records, bool asCsv, bool mapSymbols, long? maxRecords, CancellationToken cancellationToken)
        {
            RecordWriter writer = new(output, asCsv, mapSymbols);
            long count = Math.Min(records.Length, maxRecords ?? long.MaxValue);
            for(long i = 0; i < count; i++)
            {
                if(i % 10_000 == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                writer.Write(records[i]);
            }
        }
    }
}
