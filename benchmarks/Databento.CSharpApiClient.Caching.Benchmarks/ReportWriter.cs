using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Archive.DbnPack;

using Microsoft.Win32;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// Renders the saved step results as a Markdown report: the machine, the data set, a summary, each step's time and memory, the query latencies and what to keep in mind reading them
    /// </summary>
    internal static class ReportWriter
    {
        private const string NotMeasured = "\u2014";

        /// <summary>
        /// Writes the report of a run
        /// </summary>
        /// <param name="settings">The run's settings</param>
        /// <param name="market">The generated data, or <c>null</c> for a run on a real cache</param>
        /// <param name="results">The steps' saved results</param>
        public static string Write(BenchmarkSettings settings, SyntheticMarket market, IReadOnlyDictionary<string, StepResult> results)
        {
            StringBuilder text = new();
            text.AppendLine("# Databento.CSharpApiClient.Caching benchmark");
            text.AppendLine();
            text.AppendLine(settings.IsRealCache
                ? "Made by the benchmark app in this repository's `benchmarks/` folder, on a copy of an existing cache that `SourceCache` in its settings names: the data is the cache owner's own, "
                    + "and this report holds the run's timings and counts and the cache's datasets, schemas and date ranges, none of its records. Databento is never called."
                : "Made by the benchmark app in this repository's `benchmarks/` folder, on synthetic data it generates from `benchmark.json`: no market data is downloaded and Databento is never "
                    + "called. Run it to get this report for your own machine and settings.");
            text.AppendLine();
            text.AppendLine(Invariant($"Machine: {CpuName()}, {Environment.ProcessorCount} logical cores, {GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1024.0 / 1024.0 / 1024.0:N0} GB RAM,")
                + Invariant($" {RuntimeInformation.OSDescription}, {RuntimeInformation.FrameworkDescription}, {(GCSettings.IsServerGC ? "Server" : "Workstation")} GC."));
            text.AppendLine();
            text.AppendLine(Invariant($"Disk: {DiskLine(settings)}; the cache, the backup and the restored copy are all on it."));
            text.AppendLine();
            if(!settings.IsRealCache)
            {
                text.AppendLine(Invariant($"Data: synthetic, {market.TradingDays.Count:N0} trading days from {settings.StartDate:yyyy-MM-dd} to {settings.EndDate:yyyy-MM-dd}, seed {settings.Seed}."));
                text.AppendLine();
            }

            // what the query steps ran with, as they recorded it; a result saved before they recorded it names neither
            StepResult[] queried = results.Values.Where(step => step.Name.StartsWith("query-", StringComparison.Ordinal)).ToArray();
            string versions = string.Join(", ", queried.Select(step => step.PackageVersion).Where(version => version != null).Distinct(StringComparer.Ordinal));
            string budgets = string.Join(
                ", ",
                queried.Where(step => step.Values.ContainsKey("ArchiveMemoryBudgetMiB")).Select(step => Invariant($"{step.Values["ArchiveMemoryBudgetMiB"]:N0} MiB")).Distinct(StringComparer.Ordinal));
            text.AppendLine(Invariant($"Package: Databento.CSharpApiClient.Caching {(versions.Length > 0 ? versions : "not recorded")}; the client's ")
                + Invariant($"`ArchiveIndexMemoryBudget` {(budgets.Length > 0 ? budgets : "not recorded")}, as the query steps ran."));
            text.AppendLine();
            // the last step to write the archive decides its format, as a rebuild set to another format converts it
            StepResult archived = results.Values.Where(step => step.Name is "compact" or "rebuild").OrderBy(step => step.FinishedUtc).LastOrDefault();
            if(archived != null)
            {
                text.AppendLine(Invariant($"Archive format: {CompactedFormat(settings, archived)}, as the {archived.Name} step wrote it."));
                text.AppendLine();
            }

            if(settings.IsRealCache)
            {
                AppendRealData(text, settings, results);
            }
            else
            {
                text.AppendLine("| Root | Schema | Contracts a day | Records a contract-day | Symbol-days |");
                text.AppendLine("|---|---|--:|--:|--:|");
                foreach(InstrumentSettings instrument in settings.Instruments)
                {
                    string schema = Invariant($"{SyntheticMarket.GetDataset(instrument)} {SyntheticMarket.GetSchema(instrument)}");
                    long symbolDays = (long)instrument.ContractsPerDay * market.TradingDays.Count;
                    text.AppendLine(Invariant($"| {instrument.Root} | {schema} | {instrument.ContractsPerDay:N0} | {instrument.RecordsPerDay:N0} | {symbolDays:N0} |"));
                }
            }

            AppendSummary(text, settings, results);
            text.AppendLine();
            text.AppendLine("## Steps");
            text.AppendLine();
            text.AppendLine("*Peak working set* is the process's memory held in RAM, shared pages such as the runtime's included; *peak committed* is the private memory it committed, which Server "
                + "GC sets well above it, one heap per core.");
            text.AppendLine();
            int stepsTable = text.Length;
            text.AppendLine("| Step | What | Time | Rate | Peak working set | Peak committed | Cores busy |");
            text.AppendLine("|---|---|--:|--:|--:|--:|--:|");
            AppendStep(
                text,
                results,
                "import",
                step => Invariant($"{step.Values["SourceFiles"]:N0} files, {step.Values["SourceBytes"] / 1e9:N2} GB copied, {step.Values["ArchiveFilesUnpacked"]:N0} archive files unpacked,")
                    + Invariant($" {step.Values["DayFiles"]:N0} day files, {step.Values["DayFileBytes"] / 1e9:N2} GB"),
                step => Invariant($"{step.Values["DayFilesPerSecond"]:N0} files/s"));
            AppendStep(
                text,
                results,
                "seed",
                step => Invariant($"{step.Values["DayFilesWritten"]:N0} day files, {step.Values["BytesWritten"] / 1e9:N2} GB"),
                step => Invariant($"{step.Values["DayFilesPerSecond"]:N0} files/s"));
            AppendStep(
                text,
                results,
                "compact",
                step => Invariant($"{step.Values["DayFilesAbsorbed"]:N0} day files into {step.Values["FullFilesWritten"]:N0} {CompactedFormat(settings, step)} files,")
                    + Invariant($" {step.Values["BytesBefore"] / 1e9:N2} GB to {step.Values["BytesAfter"] / 1e9:N2} GB"),
                step => Invariant($"{step.Values["DayFilesPerSecond"]:N0} files/s, {step.Values["RowsPerSecond"] / 1e6:N1} M rows/s"));
            AppendStep(
                text,
                results,
                "rebuild",
                step => Invariant($"{step.Values["GroupsCompacted"]:N0} group-months rewritten, {step.Values["BytesBefore"] / 1e9:N2} GB to {step.Values["BytesAfter"] / 1e9:N2} GB"),
                step => Invariant($"{step.Values["RowsPerSecond"] / 1e6:N1} M rows/s"));
            AppendStep(text, results, "backup", step => Invariant($"{step.Values["Files"]:N0} files, {step.Values["Bytes"] / 1e9:N2} GB"), step => MegabytesPerSecond(step.Values["MBPerSecond"]));
            AppendStep(text, results, "restore", step => Invariant($"{step.Values["Files"]:N0} files, {step.Values["Bytes"] / 1e9:N2} GB"), step => MegabytesPerSecond(step.Values["MBPerSecond"]));
            AppendStep(
                text,
                results,
                "unpack",
                step => Invariant($"{step.Values["ArchiveFilesDeleted"]:N0} archive files into {step.Values["DayFilesWritten"]:N0} day files, {step.Values["BytesBefore"] / 1e9:N2} GB ")
                    + Invariant($"to {step.Values["BytesAfter"] / 1e9:N2} GB"),
                step => Invariant($"{step.Values["DayFilesPerSecond"]:N0} files/s"));
            AppendNotMeasuredNote(text, stepsTable);

            text.AppendLine();
            text.AppendLine("## Reading a contract's day");
            text.AppendLine();
            text.AppendLine(settings.IsRealCache
                ? Invariant($"One call per symbol-day, `CacheMode.CacheOnly`, the passes run for each dataset and schema of the cache. *Random* picks symbol-days anywhere in the schema's data; ")
                    + Invariant($"*sequential* reads runs of up to {RealCache.SequentialRunLength} symbols of one day in name order, which for options is root, expiration, call or put, then ")
                    + Invariant($"strike. *First* is a new client; *repeat* is the same reads again on it. *Allocated a read* is the garbage each read leaves for the collector; *GCs* counts the ")
                    + Invariant($"collections of generations 0, 1 and 2 during the pass and *GC pause* the time they stopped the readers; *heap kept* is the managed heap after the pass and a ")
                    + Invariant($"full collection, with the client still open.")
                : "One call per symbol-day, `CacheMode.CacheOnly`. *Random* picks symbol-days anywhere in the data; *sequential* reads runs of up to 200 neighboring contracts of one day, calls and "
                    + "puts in strike order, expiration by expiration. *First* is a new client; *repeat* is the same reads again on it. *Allocated a read* is the garbage each read leaves for the "
                    + "collector; *GCs* counts the collections of generations 0, 1 and 2 during the pass and *GC pause* the time they stopped the readers; *heap kept* is the managed heap "
                    + "after the pass and a full collection, with the client still open.");
            AppendOrderBookNote(text, results);
            text.AppendLine();
            int queriesTable = text.Length;
            bool schemas = HasSchemaColumn(settings, results);
            text.AppendLine(Invariant($"| Cache |{SchemaHeader(schemas)} Order | Readers | Pass | Mean | p50 | p95 | p99 | Reads/s | Records/s | Allocated a read | GCs | GC pause | Heap kept | ")
                + Invariant($"Peak working set | Peak committed |"));
            text.AppendLine(Invariant($"|---|{SchemaRule(schemas)}---|--:|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|"));
            foreach(StepResult step in results.Values.Where(step => step.Name.StartsWith("query-", StringComparison.Ordinal)).OrderBy(step => step.FinishedUtc))
            {
                foreach(QueryPassResult pass in step.Queries)
                {
                    text.AppendLine(Invariant($"| {CacheName(step.Name.Substring(6))} |{SchemaCell(pass, schemas)} {pass.Order} | {pass.Readers} | {(pass.Repeat ? "repeat" : "first")} ")
                        + Invariant($"| {pass.MeanMs:N2} ms ")
                        + Invariant($"| {pass.P50Ms:N2} ms | {pass.P95Ms:N2} ms | {pass.P99Ms:N2} ms ")
                        + Invariant($"| {pass.QueriesPerSecond:N0} | {Records(pass.RecordsPerSecond)} | {pass.AllocatedBytesPerRead / 1024:N0} KB | {Collections(pass)} ")
                        + Invariant($"| {(pass.GcPauseMs.HasValue ? Invariant($"{pass.GcPauseMs:N1} ms") : NotMeasured)} | {pass.RetainedHeapMB:N0} MB ")
                        + Invariant($"| {Megabytes(pass.PeakWorkingSetMB)} | {pass.PeakPrivateMemoryMB:N0} MB |"));
                }
            }

            AppendNotMeasuredNote(text, queriesTable);
            AppendTransport(text, results);
            AppendCaveats(text, settings, results);
            return text.ToString();
        }

        /// <summary>
        /// Appends the transport step's tables, one for each dataset, schema and shape of response, when the run has that step
        /// </summary>
        private static void AppendTransport(StringBuilder text, IReadOnlyDictionary<string, StepResult> results)
        {
            if(!results.TryGetValue("transport", out StepResult step) || step.Transport == null)
            {
                return;
            }

            const string Baseline = "zstd 3";
            text.AppendLine();
            text.AppendLine("## Sending responses");
            text.AppendLine();
            text.AppendLine("Historical responses sent from the reference's day files, on one core, as a stream and as blocks, each encoded for the response; what the cache stores, sent as it is, "
                + "is in each shape's *Sent as stored* table: "
                + "*zstd* is the response's records in time order compressed whole at that level, an hour's being the records of one whole UTC hour of a symbol-day; *DbnBlock* is each "
                + "symbol-day's records cut and encoded into blocks as compaction writes them, at level 3, a block a day, or one for each 15 minutes of a 1-second schema, under each choice of "
                + "encoding: *WordTransformShuffleZstd*, the default but for statistics, in encoding 2, its words transformed and shuffled, *Smallest* both ways keeping the smaller, *ZstdOnly* in "
                + "plain zstd. Only records are compared, not the metadata. Each figure is a response's mean, over the responses the row sent: *bytes* what it sends, *encode* the server's "
                + "time, *decode* the client's back to DBN records, *send* the bytes' time over the link, and *combined delivery* the server's encode, the send and the client's decode added. "
                + "Every response was decoded and checked to hold exactly its records.");
            text.AppendLine();
            text.AppendLine("*No figure includes reading the records from disk, which every row needs and the query steps measure: the times are the bytes and their coding alone. "
                + "A real request also adds its protocol's: a connection, a TLS handshake, HTTP headers and at least one round trip, the same whatever the response's size, so they "
                + "bury the saving on a small response such as one symbol's 1-minute day, and matter less as responses grow, to a 1-second day or a whole chain.*");
            foreach(TransportResult measured in step.Transport)
            {
                string shape = measured.Shape switch
                {
                    "hour" => "one symbol, one hour",
                    "day" => "one symbol, one day",
                    "month" => "one symbol, a month",
                    "chain" => "a whole options chain, one day",
                    _ => measured.Shape,
                };
                text.AppendLine();
                string parts = measured.Shape switch
                {
                    "month" => " days",
                    "chain" => " contracts",
                    _ => null,
                };
                string range = parts == null ? string.Empty
                    : measured.MinSymbolDays == measured.MaxSymbolDays ? Invariant($"{measured.MinSymbolDays:N0}{parts} and ")
                    : Invariant($"{measured.MinSymbolDays:N0} to {measured.MaxSymbolDays:N0}{parts} and ");
                bool wholeDays = DbnPackArchive.GetSliceLength(measured.Schema) == DbnPackSliceLength.Day;
                string blocks = wholeDays ? (measured.Shape == "hour" ? "the hour as one block" : "a block a day") : "a block each 15 minutes";
                string sampled = measured.Responses > 0
                    ? Invariant($"{measured.Responses:N0} responses sampled, of {range}{FormatResponseBytes((double)measured.RecordBytes / measured.Responses)} of records each on average")
                    : "no response sampled";
                text.AppendLine(Invariant($"{measured.Dataset} {measured.Schema}, {shape}: {sampled}. DbnBlock encodes {(measured.Shape == "chain" ? "a block per contract" : blocks)}."));
                text.AppendLine();
                text.AppendLine("| Encoding | Bytes | Of zstd 3 | Encode | Decode | Send at 100 Mb/s | Send at 1 Gb/s |");
                text.AppendLine("|---|--:|--:|--:|--:|--:|--:|");
                List<string> delivered = new();
                TransportEncodingResult baseline = measured.Encodings.FirstOrDefault(encoding => encoding.Encoding == Baseline);
                double baselineBytes = baseline == null ? 0 : MeanBytes(measured, baseline);
                foreach(TransportEncodingResult encoding in measured.Encodings.Where(encoding => !TransportMeasurer.IsStoredModel(encoding.Encoding)))
                {
                    int sent = measured.Responses - encoding.SkippedResponses;
                    if(sent <= 0)
                    {
                        text.AppendLine(Invariant($"| {encoding.Encoding} | {NotMeasured} | {NotMeasured} | {NotMeasured} | {NotMeasured} | {NotMeasured} | {NotMeasured} |"));
                        delivered.Add(Invariant($"| {encoding.Encoding} | {NotMeasured} | {NotMeasured} |"));
                        continue;
                    }

                    double bytes = MeanBytes(measured, encoding);
                    string share = encoding.Encoding == Baseline ? "100%" : baselineBytes > 0 ? Invariant($"{100.0 * bytes / baselineBytes:N1}%") : NotMeasured;
                    double encodeMs = encoding.EncodeMs / sent;
                    double decodeMs = encoding.DecodeMs / sent;
                    double sendSlowMs = bytes * 8 / 100e6 * 1000;
                    double sendFastMs = bytes * 8 / 1e9 * 1000;
                    text.AppendLine(Invariant($"| {encoding.Encoding} | {FormatResponseBytes(bytes)} | {share} | {(encodeMs == 0 ? "0 ms" : FormatResponseMs(encodeMs))} ")
                        + Invariant($"| {FormatResponseMs(decodeMs)} | {FormatResponseMs(sendSlowMs)} | {FormatResponseMs(sendFastMs)} |"));
                    delivered.Add(Invariant($"| {encoding.Encoding} | {FormatResponseMs(encodeMs + sendSlowMs + decodeMs)} | {FormatResponseMs(encodeMs + sendFastMs + decodeMs)} |"));
                }

                text.AppendLine();
                text.AppendLine("Combined delivery - server encode + send over wire + client decode:");
                text.AppendLine();
                text.AppendLine("| Encoding | At 100 Mb/s | At 1 Gb/s |");
                text.AppendLine("|---|--:|--:|");
                delivered.ForEach(row => text.AppendLine(row));

                TransportEncodingResult smallest = measured.Encodings.FirstOrDefault(encoding => encoding.Encoding == Invariant($"DbnBlock {DbnBlockEncodingChoice.Smallest}"));
                if(smallest?.Blocks > 0)
                {
                    text.AppendLine();
                    text.AppendLine(Invariant($"Under Smallest, {smallest.ZstdBlocks:N0} of {smallest.Blocks:N0} blocks ({100.0 * smallest.ZstdBlocks / smallest.Blocks:N1}%) ")
                        + "were kept in plain zstd.");
                }

                AppendSentAsStored(text, measured, baselineBytes);
            }
        }

        /// <summary>
        /// Appends a shape's models that send what is stored: the day files and the blocks compaction wrote, as they are, and for an hour each cut to the window on the server and encoded again,
        /// with what a server could price the responses at without decoding
        /// </summary>
        private static void AppendSentAsStored(StringBuilder text, TransportResult measured, double baselineBytes)
        {
            List<TransportEncodingResult> models = measured.Encodings.Where(encoding => TransportMeasurer.IsStoredModel(encoding.Encoding)).ToList();
            if(models.Count == 0)
            {
                return;
            }

            text.AppendLine();
            text.AppendLine("Sent as stored - what the cache keeps, sent as it is with no work on the server, and, for an hour of a schema stored a day to a unit, each decoded on the server, "
                + "cut to the hour and encoded again; the client decodes what it gets and keeps the window. *Server* is that decode, cut and encode; a read of what is stored, which every model "
                + "needs, is left out. A day file is sent whole, its DBN header and metadata included, which every other row leaves out:");
            text.AppendLine();
            text.AppendLine("| Model | Bytes | Of zstd 3 | Server | Client decode | Delivered at 100 Mb/s | Delivered at 1 Gb/s | Records dropped |");
            text.AppendLine("|---|--:|--:|--:|--:|--:|--:|--:|");
            List<string> notes = new();
            foreach(TransportEncodingResult model in models)
            {
                if(model.SkippedResponses > 0)
                {
                    notes.Add(Invariant($"*{model.Encoding}* left out {model.SkippedResponses:N0} responses, a symbol-day of each in no DbnPack file of the cache, ")
                        + "so its figures are of the others, and its share of zstd 3 compares means over different responses.");
                }

                int sent = measured.Responses - model.SkippedResponses;
                if(sent <= 0)
                {
                    text.AppendLine(Invariant($"| {model.Encoding} | {NotMeasured} | {NotMeasured} | {NotMeasured} | {NotMeasured} | {NotMeasured} | {NotMeasured} | {NotMeasured} |"));
                    continue;
                }

                bool asStored = model.Encoding == TransportMeasurer.Stored || model.Encoding == TransportMeasurer.StoredDayFiles;
                double bytes = MeanBytes(measured, model);
                string share = baselineBytes > 0 ? Invariant($"{100.0 * bytes / baselineBytes:N1}%") : NotMeasured;
                double serverMs = asStored ? 0 : model.EncodeMs / sent;
                double decodeMs = model.DecodeMs / sent;
                double sendSlowMs = bytes * 8 / 100e6 * 1000;
                double sendFastMs = bytes * 8 / 1e9 * 1000;
                // results written before the kept bytes were counted held every response's records as kept
                long decoded = (model.KeptRecordBytes > 0 || !asStored ? model.KeptRecordBytes : measured.RecordBytes) + model.ExcessRecordBytes;
                string dropped = asStored && decoded > 0 ? Invariant($"{100.0 * model.ExcessRecordBytes / decoded:N1}%") : "0%";
                text.AppendLine(Invariant($"| {model.Encoding} | {FormatResponseBytes(bytes)} | {share} | {(serverMs == 0 ? "0 ms" : FormatResponseMs(serverMs))} | {FormatResponseMs(decodeMs)} ")
                    + Invariant($"| {FormatResponseMs(serverMs + sendSlowMs + decodeMs)} | {FormatResponseMs(serverMs + sendFastMs + decodeMs)} | {dropped} |"));
                if(asStored)
                {
                    notes.Add(Invariant($"*{model.Encoding}*: the server's read took {FormatResponseMs(model.EncodeMs / sent)} a response, much of it from the operating system's file cache."));
                }

                // results written before the priced responses were counted priced every response sent
                int priced = model.PricedResponses > 0 ? model.PricedResponses : sent;
                if(model.Encoding == TransportMeasurer.Stored && model.PricedUnpackedBytes > 0)
                {
                    notes.Add(Invariant($"*{model.Encoding}* is priced from the DbnPack index without decoding, at {(double)model.PricedRecords / priced:N0} records, ")
                        + Invariant($"{FormatResponseBytes((double)model.PricedUnpackedBytes / priced)}")
                        + " unpacked, a response: the records of the blocks sent, checked against what the client decoded.");
                }

                if(model.Encoding == TransportMeasurer.StoredDayFiles && (model.PricedUnpackedBytes > 0 || model.UnpricedUnits > 0))
                {
                    string mean = model.PricedUnpackedBytes > 0 ? Invariant($", {FormatResponseBytes((double)model.PricedUnpackedBytes / priced)} a response") : string.Empty;
                    string over = model.UnpricedUnits > 0 ? Invariant($" over the {model.PricedResponses:N0} responses whose files all state it") : string.Empty;
                    notes.Add(Invariant($"*{model.Encoding}* is priced without decoding from the DBN size each file's zstd frame states, header included{mean}{over}, ")
                        + "checked against what the client decoded"
                        + (model.UnpricedUnits > 0 ? Invariant($"; {model.UnpricedUnits:N0} files, written by 1.9 or earlier, state no size and could not be priced so.") : "."));
                }
            }

            if(!models.Any(model => model.Encoding == TransportMeasurer.Stored))
            {
                notes.Add("No DbnPack file was in the run's cache, so no stored blocks were sent: compact it to DbnPack before the `transport` step to send them.");
            }

            foreach(string note in notes)
            {
                text.AppendLine();
                text.AppendLine(note);
            }
        }

        /// <summary>
        /// A response's mean bytes under an encoding, over the responses it sent
        /// </summary>
        private static double MeanBytes(TransportResult measured, TransportEncodingResult encoding)
        {
            int sent = measured.Responses - encoding.SkippedResponses;
            return sent > 0 ? (double)encoding.Bytes / sent : 0;
        }

        /// <summary>
        /// A response's bytes in KB to three figures, or in MB from 1,000 KB up
        /// </summary>
        private static string FormatResponseBytes(double bytes)
        {
            return bytes >= 999_500 ? FormatThreeFigures(bytes / 1e6) + " MB" : FormatThreeFigures(bytes / 1e3) + " KB";
        }

        /// <summary>
        /// A response's milliseconds to three figures, or whole from 100 ms up, so a few microseconds and a chain's seconds both read in one column
        /// </summary>
        private static string FormatResponseMs(double milliseconds)
        {
            return FormatThreeFigures(milliseconds) + " ms";
        }

        /// <summary>
        /// A value to three figures, or whole from 100 up; the decimals go by the value as rounded, so 0.9997 reads 1.00, not 1.000
        /// </summary>
        private static string FormatThreeFigures(double value)
        {
            return value switch
            {
                >= 99.95 => Invariant($"{value:N0}"),
                >= 9.995 => Invariant($"{value:N1}"),
                >= 0.9995 => Invariant($"{value:N2}"),
                _ => Invariant($"{value:N3}"),
            };
        }

        private static void AppendSummary(StringBuilder text, BenchmarkSettings settings, IReadOnlyDictionary<string, StepResult> results)
        {
            List<(string Cache, QueryPassResult Pass)> passes = new();
            foreach(string cache in new[] { "dayfiles", "archive", "unpacked" })
            {
                if(results.TryGetValue("query-" + cache, out StepResult step))
                {
                    passes.AddRange(step.Queries.Where(pass => !pass.Repeat).Select(pass => (cache, pass)));
                }
            }

            if(passes.Count == 0)
            {
                return;
            }

            text.AppendLine();
            text.AppendLine("## Summary");
            text.AppendLine();
            text.AppendLine("Reading one contract's day, first pass on a new client. *Day files* is the cache as downloads leave it; *archive* is after compaction into monthly archive files, in "
                + "the format the compact step names; *unpacked* is the restored archive unpacked back into day files.");
            AppendOrderBookNote(text, results);
            text.AppendLine();
            int summaryTable = text.Length;
            bool schemas = HasSchemaColumn(settings, results);
            text.AppendLine(Invariant($"| Cache |{SchemaHeader(schemas)} Order | Readers | Mean | p99 | Reads/s | Peak working set |"));
            text.AppendLine(Invariant($"|---|{SchemaRule(schemas)}---|--:|--:|--:|--:|--:|"));
            foreach((string cache, QueryPassResult pass) in passes)
            {
                text.AppendLine(Invariant($"| {CacheName(cache)} |{SchemaCell(pass, schemas)} {pass.Order} | {pass.Readers} | {pass.MeanMs:N1} ms | {pass.P99Ms:N1} ms ")
                    + Invariant($"| {pass.QueriesPerSecond:N0} | {Megabytes(pass.PeakWorkingSetMB)} |"));
            }

            AppendNotMeasuredNote(text, summaryTable);

            // the restored copy is read against what was backed up: the archive when the backup came after a compaction, day files otherwise
            bool restoredArchive = results.TryGetValue("compact", out StepResult compacted) && results.TryGetValue("backup", out StepResult backedUp) && compacted.FinishedUtc < backedUp.FinishedUtc;
            string original = restoredArchive ? "archive" : "day files";
            if(results.TryGetValue(restoredArchive ? "query-archive" : "query-dayfiles", out StepResult archive) && results.TryGetValue("query-restored", out StepResult restored))
            {
                double[] ratios = restored.Queries
                    .Select(
                        pass => (Restored: pass, Original: archive.Queries.FirstOrDefault(
                            before => before.Dataset == pass.Dataset && before.Schema == pass.Schema && before.Order == pass.Order && before.Readers == pass.Readers && before.Repeat == pass.Repeat)))
                    .Where(pair => pair.Original != null && pair.Original.MeanMs > 0)
                    .Select(pair => pair.Restored.MeanMs / pair.Original.MeanMs)
                    .ToArray();
                if(ratios.Length > 0)
                {
                    // the check runs once for each first and repeat pair, over the same reads
                    long checkedReads = restored.Queries.Where(pass => !pass.Repeat).Sum(pass => (long)pass.Queries);
                    string matched = restored.Values.TryGetValue("Mismatches", out double mismatches) ? Invariant($", {mismatches:N0} mismatched") : string.Empty;
                    text.AppendLine();
                    text.AppendLine(Invariant($"After a backup and a restore, the restored copy was read with the same queries: {checkedReads:N0} reads checked ")
                        + Invariant($"against {(settings.IsRealCache ? "the imported day files" : "the generated records")}{matched}, and pass means from {ratios.Min() * 100:N0}% ")
                        + Invariant($"to {ratios.Max() * 100:N0}% of those on the {original} it was backed up from."));
                }
            }
        }

        private static void AppendCaveats(StringBuilder text, BenchmarkSettings settings, IReadOnlyDictionary<string, StepResult> results)
        {
            text.AppendLine();
            text.AppendLine("## Reading these numbers");
            text.AppendLine();
            text.AppendLine("- *First* passes are not cold reads: the operating system's file cache keeps what earlier passes and steps read, and a machine with more RAM than the archive serves "
                + "most of it from memory.");
            double heldBefore = results.Values.Where(step => step.Values.ContainsKey("HeapBeforeReadsMB")).Select(step => step.Values["HeapBeforeReadsMB"]).DefaultIfEmpty().Max();
            if(heldBefore > 0)
            {
                text.AppendLine(Invariant($"- *Heap kept* counts the {heldBefore:N0} MB the app held before its first read, most of it the listing of the reference's symbol-days, which the query ")
                    + Invariant($"passes pick from."));
            }

            if(settings.IsRealCache)
            {
                text.AppendLine("- Reads are checked against the reference's day files: the source's own where it held day files, and where it held archive files, the day files the unpacker wrote "
                    + "from them, so a fault shared by the archive's writer and its unpacker would not show as a mismatch.");
            }
            if(results.TryGetValue("compact", out StepResult compact)
                && !settings.IsRealCache
                && compact.Values.TryGetValue("BytesAfter", out double bytes)
                && compact.Values.TryGetValue("RowsWritten", out double rows)
                && rows > 0)
            {
                string records = settings.Instruments.Any(instrument => instrument.IsOrderBook) ? "quotes and order book are" : "quotes are";
                text.AppendLine(Invariant($"- The synthetic {records} random walks, and the archive holds {bytes / rows:N1} bytes a record here, all schemas together. Real data compresses ")
                    + Invariant($"differently, so an archive of real data has another size for the same records."));
            }

            if(!results.TryGetValue("query-archive", out StepResult archive))
            {
                return;
            }

            // on a real cache each dataset and schema has passes of its own; generated data has one set, of neither
            foreach((string dataset, string schema) in archive.Queries.Select(pass => (pass.Dataset, pass.Schema)).Distinct())
            {
                AppendArchiveCaveats(text, archive, compact, dataset, schema);
            }
        }

        /// <summary>
        /// Notes what the archive passes of one dataset and schema show, when they show it: random reads far slower than sequential ones, more readers no faster
        /// </summary>
        private static void AppendArchiveCaveats(StringBuilder text, StepResult archive, StepResult compact, string dataset, string schema)
        {
            string of = schema == null ? string.Empty : Invariant($" of {dataset} {schema}");
            QueryPassResult random = FindPass(archive, dataset, schema, "random", 1);
            QueryPassResult sequential = FindPass(archive, dataset, schema, "sequential", 1);
            if(random != null && sequential != null && random.MeanMs > 5 * sequential.MeanMs)
            {
                string files = compact != null && compact.Values.TryGetValue("FullFilesWritten", out double written) ? Invariant($"; the archive here has {written:N0} full files") : string.Empty;
                text.AppendLine(Invariant($"- Random reads{of} over the archive took {random.MeanMs:N1} ms on average with 1 reader (p99 {random.P99Ms:N0} ms), sequential ")
                    + Invariant($"ones {sequential.MeanMs:N1} ms. The client keeps the indexes of the archive versions it reads, one for each dataset, schema, root and month, a full file ")
                    + Invariant($"with its delta{files}, up to the `ArchiveIndexMemoryBudget` above, and their files open up to `MaxOpenArchiveFiles` and `OpenParquetFileMemoryBudget`, ")
                    + Invariant($"closing one no read used for one to two minutes. A read of a version it dropped or closed reads its index or opens its file again, while sequential reads ")
                    + Invariant($"stay in one file and reuse its index."));
            }

            QueryPassResult sequentialMany = archive.Queries.Where(pass => pass.Dataset == dataset && pass.Schema == schema && pass.Order == "sequential" && !pass.Repeat && pass.Readers > 1)
                .OrderByDescending(pass => pass.Readers)
                .FirstOrDefault();
            // only when more readers read no faster than one: a DbnPack archive's readers share its handle and do speed up
            if(sequential != null && sequentialMany != null && sequentialMany.QueriesPerSecond <= sequential.QueriesPerSecond)
            {
                text.AppendLine(Invariant($"- {sequentialMany.Readers} readers read the archive{of} sequentially at {sequentialMany.QueriesPerSecond:N0} reads a second, ")
                    + Invariant($"against {sequential.QueriesPerSecond:N0} for 1: reads of one archive file take turns on its single open reader. Each reader count reads its own set of symbol-days,")
                    + Invariant($" picked from the same seed."));
            }
        }

        private static QueryPassResult FindPass(StepResult step, string dataset, string schema, string order, int readers)
        {
            return step.Queries.FirstOrDefault(pass => pass.Dataset == dataset && pass.Schema == schema && pass.Order == order && pass.Readers == readers && !pass.Repeat);
        }

        /// <summary>
        /// Gets the format the compact step wrote, as it recorded it; a result saved before it recorded one goes by the settings
        /// </summary>
        private static ArchiveFormat CompactedFormat(BenchmarkSettings settings, StepResult step)
        {
            return step.Values.TryGetValue("ArchiveFormat", out double format) ? (ArchiveFormat)(int)format : settings.ArchiveFormat ?? ArchiveFormat.Parquet;
        }

        /// <summary>
        /// Describes the data of a run on a real cache: its datasets and schemas, with their symbol-days and days, from the imported reference
        /// </summary>
        private static void AppendRealData(StringBuilder text, BenchmarkSettings settings, IReadOnlyDictionary<string, StepResult> results)
        {
            if(!results.TryGetValue("import", out StepResult import) || import.Imported == null)
            {
                text.AppendLine("Data: a copy of an existing cache, not imported yet: the run has no import result.");
                return;
            }

            text.AppendLine(Invariant($"Data: a copy of an existing cache, {import.Values["DayFiles"]:N0} symbol-days on {import.Values["Days"]:N0} days, seed {settings.Seed} for the queries; ")
                + Invariant($"every read is checked against the day files imported from it."));
            text.AppendLine();
            text.AppendLine("| Dataset | Schema | Symbol-days | Days | First day | Last day |");
            text.AppendLine("|---|---|--:|--:|---|---|");
            foreach(ImportedSchema schema in import.Imported)
            {
                text.AppendLine(Invariant($"| {schema.Dataset} | {schema.Schema} | {schema.SymbolDays:N0} | {schema.Days:N0} | {schema.FirstDay:yyyy-MM-dd} | {schema.LastDay:yyyy-MM-dd} |"));
            }
        }

        /// <summary>
        /// Tells whether the query tables have a schema column: a run on a real cache has one, and generated data has one when an order-book instrument's passes are beside the quotes'
        /// </summary>
        private static bool HasSchemaColumn(BenchmarkSettings settings, IReadOnlyDictionary<string, StepResult> results)
        {
            return settings.IsRealCache || QueryPasses(results).Any(pass => pass.Schema != null);
        }

        /// <summary>
        /// Says how an order-book schema is read, when the run read one: an hour at a time through the client's stream
        /// </summary>
        private static void AppendOrderBookNote(StringBuilder text, IReadOnlyDictionary<string, StepResult> results)
        {
            if(QueryPasses(results).Any(pass => RecordSchema.TryGet(pass.Schema, out RecordSchema schema) && schema.IsOrderBook))
            {
                text.AppendLine();
                text.AppendLine("With an order-book schema, an mbo read is one UTC hour of a symbol-day through `StreamMboAsync`, its records counted as the stream yields them and not kept, as a "
                    + "front-month day of them is several GB; from a Parquet archive the client reads the hour's whole day, from day files and DbnPack only the slices that cover "
                    + "it: *random* picks a symbol-day and an hour of it, *sequential* reads runs of consecutive hours of one symbol-day through its last, "
                    + "and *reads/s* counts hours.");
            }
        }

        /// <summary>
        /// Gets every query pass of the run, of every query step
        /// </summary>
        private static IEnumerable<QueryPassResult> QueryPasses(IReadOnlyDictionary<string, StepResult> results)
        {
            return results.Values.Where(step => step.Name.StartsWith("query-", StringComparison.Ordinal)).SelectMany(step => step.Queries);
        }

        /// <summary>
        /// Gets a query table's schema column header, when it has the column
        /// </summary>
        private static string SchemaHeader(bool shown)
        {
            return shown ? " Schema |" : string.Empty;
        }

        /// <summary>
        /// Gets a query table's schema column rule, when it has the column
        /// </summary>
        private static string SchemaRule(bool shown)
        {
            return shown ? "---|" : string.Empty;
        }

        /// <summary>
        /// Gets a row's schema cell: its dataset and schema, or <c>quotes</c> for generated quotes, which mix them
        /// </summary>
        private static string SchemaCell(QueryPassResult pass, bool shown)
        {
            return !shown ? string.Empty : pass.Schema == null ? " quotes |" : Invariant($" {pass.Dataset} {pass.Schema} |");
        }

        private static void AppendNotMeasuredNote(StringBuilder text, int tableStart)
        {
            if(text.ToString(tableStart, text.Length - tableStart).Contains(NotMeasured, StringComparison.Ordinal))
            {
                text.AppendLine();
                text.AppendLine(Invariant($"\\* {NotMeasured} is a value the run behind this report did not measure; running the tool again measures it."));
            }
        }

        /// <summary>
        /// The collections of generations 0, 1 and 2 a pass counted, as <c>0 / 1 / 2</c>, or the not-measured mark for a run that did not count them
        /// </summary>
        private static string Collections(QueryPassResult pass)
        {
            return pass.Gen0Collections.HasValue ? Invariant($"{pass.Gen0Collections} / {pass.Gen1Collections} / {pass.Gen2Collections}") : NotMeasured;
        }

        private static string CacheName(string cache)
        {
            return cache == "dayfiles" ? "day files" : cache;
        }

        private static string MegabytesPerSecond(double rate)
        {
            return rate >= 10 ? Invariant($"{rate:N0} MB/s") : Invariant($"{rate:N1} MB/s");
        }

        private static string Records(double perSecond)
        {
            return perSecond >= 1e6 ? Invariant($"{perSecond / 1e6:N1} M") : Invariant($"{perSecond / 1e3:N0} K");
        }

        private static string Megabytes(double megabytes)
        {
            return megabytes > 0 ? Invariant($"{megabytes:N0} MB") : NotMeasured;
        }

        private static string Gigabytes(double megabytes)
        {
            return megabytes > 0 ? Invariant($"{megabytes / 1024.0:N1} GB") : NotMeasured;
        }

        /// <summary>
        /// Describes the disk the work folder is on: the configured description, and the volume it is mounted as, its format and size
        /// </summary>
        private static string DiskLine(BenchmarkSettings settings)
        {
            string volume = DescribeVolume(Path.GetFullPath(settings.WorkFolder));
            string described = string.IsNullOrWhiteSpace(settings.Disk) ? null : settings.Disk.Trim();
            return described != null && volume != null ? Invariant($"{described}, {volume}") : described ?? volume ?? "not known";
        }

        /// <summary>
        /// Describes the volume a path is on: the mount whose root is the longest one the path starts with, as a Linux path's root is always <c>/</c>;
        /// <c>null</c> when none can be read, as for a network share
        /// </summary>
        private static string DescribeVolume(string path)
        {
            try
            {
                StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                DriveInfo drive = DriveInfo.GetDrives()
                    .Where(candidate => path.StartsWith(candidate.RootDirectory.FullName, comparison))
                    .OrderByDescending(candidate => candidate.RootDirectory.FullName.Length)
                    .FirstOrDefault();
                if(drive == null || !drive.IsReady)
                {
                    return null;
                }

                return Invariant($"{drive.RootDirectory.FullName} ({drive.DriveFormat}, {drive.TotalSize / 1e9:N0} GB)");
            }
            catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
            {
                return null;
            }
        }

        private static void AppendStep(StringBuilder text, IReadOnlyDictionary<string, StepResult> results, string name, Func<StepResult, string> what, Func<StepResult, string> rate)
        {
            if(results.TryGetValue(name, out StepResult step))
            {
                TimeSpan time = TimeSpan.FromSeconds(Math.Round(step.Resources.ElapsedSeconds));
                string elapsed = time.ToString(time.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss", System.Globalization.CultureInfo.InvariantCulture);
                string peakCommitted = Invariant($"{step.Resources.PeakPrivateMemoryMB / 1024.0:N1} GB");
                text.AppendLine(
                    Invariant($"| {name} | {what(step)} | {elapsed} | {rate(step)} | {Gigabytes(step.Resources.PeakWorkingSetMB)} | {peakCommitted} | {step.Resources.AverageCoresBusy:N1} |"));
            }
        }

        private static string CpuName()
        {
            if(OperatingSystem.IsWindows())
            {
                using RegistryKey key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                if(key?.GetValue("ProcessorNameString") is string name)
                {
                    return name.Trim();
                }
            }

            if(OperatingSystem.IsLinux() && File.Exists("/proc/cpuinfo"))
            {
                string model = File.ReadLines("/proc/cpuinfo").FirstOrDefault(line => line.StartsWith("model name", StringComparison.Ordinal));
                if(model != null && model.Contains(':', StringComparison.Ordinal))
                {
                    return model.Substring(model.IndexOf(':', StringComparison.Ordinal) + 1).Trim();
                }
            }

            return RuntimeInformation.ProcessArchitecture.ToString();
        }
    }
}
