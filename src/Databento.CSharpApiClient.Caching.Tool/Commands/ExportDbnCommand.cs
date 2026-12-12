using System;
using System.Collections.Generic;
using System.CommandLine;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;

using ZstdSharp;

namespace Databento.CSharpApiClient.Caching.Tool.Commands
{
    /// <summary>
    /// <c>export dbn</c>: a symbol's cached records over UTC days as one DBN file, zstd-compressed when its name ends in <c>.zst</c>, which Databento's <c>dbn</c> tool and
    /// its Python client read as they read a download. Read as <c>show</c> reads them; written with the Databento client's <see cref="DbnWriter"/>.
    /// </summary>
    internal static class ExportDbnCommand
    {
        private const int ZstdLevel = 3;

        private const byte DbnVersion = 3;

        public static Command Create(ToolContext context, CommonOptions common)
        {
            CachedRecordQuery.Arguments queryArguments = new();
            Option<string> outputPath = new("--output", "-o")
            {
                Description = "The DBN file written: zstd-compressed when its name ends in .zst, e.g. day.dbn.zst, else plain DBN.",
                Required = true,
            };
            Option<bool> force = new("--force", "-f") { Description = "Replace the --output file when it exists." };

            Command command = new(
                "dbn",
                "Write a symbol's cached records as one DBN file, which Databento's dbn tool and Python client read. Reads only the cache: never downloads, needs no key.")
            {
                outputPath,
                force,
            };
            queryArguments.AddTo(command);
            command.SetAction((parseResult, cancellationToken) => ToolApp.RunCommandAsync(
                context,
                parseResult,
                common,
                async cacheRoot =>
                {
                    CachedRecordQuery query = queryArguments.Parse(parseResult);
                    IRecord[] records = await query.ReadAsync(cacheRoot, context.Error, cancellationToken).ConfigureAwait(false);
                    if(records == null)
                    {
                        return ExitCode.NotCached;
                    }

                    string path = parseResult.GetValue(outputPath);
                    DbnMetadata metadata = CreateMetadata(query, records);
                    await CachedRecordQuery.WriteOutputFileAsync(
                        context,
                        path,
                        parseResult.GetValue(force),
                        async fileStream =>
                        {
                            if(path.EndsWith(".zst", StringComparison.OrdinalIgnoreCase))
                            {
                                CompressionStream zstdStream = new(fileStream, ZstdLevel);
                                await using(zstdStream.ConfigureAwait(false))
                                {
                                    WriteDbn(zstdStream, metadata, query.Schema, records);
                                }
                            }
                            else
                            {
                                WriteDbn(fileStream, metadata, query.Schema, records);
                            }
                        }).ConfigureAwait(false);

                    ReportOutput.Write(
                        context.Output,
                        parseResult.GetValue(common.Json),
                        new { Path = Path.GetFullPath(path, context.CurrentDirectory), RecordCount = records.Length },
                        output => output.WriteLine(Invariant($"{records.Length:N0} record(s) written to {path}")));
                    return ExitCode.Success;
                },
                cancellationToken));
            return command;
        }

        /// <summary>
        /// Gets the file's metadata, as a Databento download of the symbol over the range has it: its raw symbol, mapped from each instrument id its records carry,
        /// over the days from the first record of that id to the last
        /// </summary>
        private static DbnMetadata CreateMetadata(CachedRecordQuery query, IRecord[] records)
        {
            return new DbnMetadata
            {
                Version = DbnVersion,
                Dataset = query.Dataset,
                Schema = ToDbnSchema(query.Schema),
                Start = query.StartUtc,
                End = query.EndUtc,
                STypeIn = DbnSType.RawSymbol,
                STypeOut = DbnSType.InstrumentId,
                Symbols = new List<string> { query.Symbol },
                Mappings = new List<DbnSymbolMapping>
                {
                    new()
                    {
                        RawSymbol = query.Symbol,
                        Intervals = records
                            .GroupBy(record => record.InstrumentId)
                            .OrderBy(idRecords => idRecords.Min(record => GetDay(record, query.FirstDay)))
                            .ThenBy(idRecords => idRecords.Key)
                            .Select(idRecords => new DbnMappingInterval
                            {
                                StartDate = ToDate(idRecords.Min(record => GetDay(record, query.FirstDay))),
                                EndDate = ToDate(idRecords.Max(record => GetDay(record, query.FirstDay)).AddDays(1)),
                                Symbol = idRecords.Key.ToString(CultureInfo.InvariantCulture),
                            })
                            .ToList(),
                    },
                },
            };
        }

        /// <summary>
        /// Gets the UTC day of a record's event time, or the range's first day for a record without one
        /// </summary>
        private static DateOnly GetDay(IRecord record, DateOnly firstDay)
        {
            return record.TsEventUtc.HasValue ? DateOnly.FromDateTime(record.TsEventUtc.Value) : firstDay;
        }

        private static uint ToDate(DateOnly day)
        {
            return (uint)((day.Year * 10000) + (day.Month * 100) + day.Day);
        }

        private static DbnSchema ToDbnSchema(string schema)
        {
            return schema switch
            {
                "cbbo-1s" => DbnSchema.Cbbo1S,
                "cbbo-1m" => DbnSchema.Cbbo1M,
                "bbo-1s" => DbnSchema.Bbo1S,
                "bbo-1m" => DbnSchema.Bbo1M,
                "tcbbo" => DbnSchema.Tcbbo,
                "trades" => DbnSchema.Trades,
                "ohlcv-1s" => DbnSchema.Ohlcv1S,
                "ohlcv-1m" => DbnSchema.Ohlcv1M,
                "ohlcv-1h" => DbnSchema.Ohlcv1H,
                "ohlcv-1d" => DbnSchema.Ohlcv1D,
                "statistics" => DbnSchema.Statistics,
                "tbbo" => DbnSchema.Tbbo,
                "imbalance" => DbnSchema.Imbalance,
                "status" => DbnSchema.Status,
                _ => throw new UsageException(Invariant($"The cache keeps no schema {schema}.")),
            };
        }

        private static void WriteDbn(Stream dbnStream, DbnMetadata metadata, string schema, IRecord[] records)
        {
            switch(schema)
            {
                case "cbbo-1s":
                case "cbbo-1m":
                    DbnWriter.WriteCbbo(dbnStream, metadata, records.Cast<CbboRecordDbn>());
                    break;
                case "bbo-1s":
                case "bbo-1m":
                    DbnWriter.WriteBbo(dbnStream, metadata, records.Cast<BboRecordDbn>());
                    break;
                case "tcbbo":
                    DbnWriter.WriteTcbbo(dbnStream, metadata, records.Cast<TcbboRecordDbn>());
                    break;
                case "trades":
                    DbnWriter.WriteTrades(dbnStream, metadata, records.Cast<TradeRecordDbn>());
                    break;
                case "statistics":
                    DbnWriter.WriteStatistics(dbnStream, metadata, records.Cast<StatisticsRecordDbn>());
                    break;
                case "tbbo":
                    DbnWriter.WriteTbbo(dbnStream, metadata, records.Cast<TbboRecordDbn>());
                    break;
                case "imbalance":
                    DbnWriter.WriteImbalance(dbnStream, metadata, records.Cast<ImbalanceRecordDbn>());
                    break;
                case "status":
                    DbnWriter.WriteStatus(dbnStream, metadata, records.Cast<StatusRecordDbn>());
                    break;
                case "ohlcv-1s":
                case "ohlcv-1m":
                case "ohlcv-1h":
                case "ohlcv-1d":
                    DbnWriter.WriteOhlcv(dbnStream, metadata, records.Cast<OhlcvRecordDbn>());
                    break;
                default:
                    throw new UsageException(Invariant($"The cache keeps no schema {schema}."));
            }
        }
    }
}
