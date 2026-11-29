using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Archive.Dbn;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// Measures the DBN archive prototype (#44) against the Parquet archive on a run's data: it writes a DBN archive file per group-month
    /// from the unpacked day files, then reads the same symbol-days the query step picks from both archives, straight from their readers
    /// with every file opened once, and checks every DBN read against the generated records.
    /// </summary>
    internal static class DbnArchiveProbe
    {
        public static async Task RunAsync(BenchmarkSettings settings, SyntheticMarket market, CancellationToken cancellationToken)
        {
            StringBuilder report = new();
            report.AppendLine("# DBN archive probe").AppendLine();
            long parquetBytes = Directory.EnumerateFiles(settings.CacheRoot, "*" + ArchiveFileName.Extension, SearchOption.AllDirectories).Sum(path => new FileInfo(path).Length);
            report.AppendLine(Invariant($"The Parquet archive of the data is {parquetBytes / 1e9:N2} GB.")).AppendLine();

            // the two orders a rebuild could sort a version's blocks in; the index is sorted by symbol either way
            Dictionary<string, Dictionary<string, DbnArchiveReader>> layouts = new(StringComparer.Ordinal);
            foreach(string layout in new[] { "dbn-by-day", "dbn-by-symbol" })
            {
                Stopwatch built = Stopwatch.StartNew();
                (int files, long dayFiles, long bytesIn, long bytesOut) = await BuildAsync(settings.RestoredRoot, Path.Combine(settings.WorkFolder, layout), layout == "dbn-by-day", cancellationToken).ConfigureAwait(false);
                built.Stop();
                report.AppendLine(Invariant($"{layout}: built {files} files from {dayFiles:N0} day files, {bytesIn / 1e9:N2} GB of day files to {bytesOut / 1e9:N2} GB, in {built.Elapsed.TotalSeconds:N0} s ({dayFiles / built.Elapsed.TotalSeconds:N0} files/s), every day decoded once to count its records.")).AppendLine();
            }

            Dictionary<string, object> parquet = new(StringComparer.Ordinal);
            long heapBefore = Heap();
            Stopwatch opened = Stopwatch.StartNew();
            foreach(string path in Directory.EnumerateFiles(settings.CacheRoot, "*" + ArchiveFileName.Extension, SearchOption.AllDirectories))
            {
                parquet.Add(KeyOfName(Path.GetFileName(path)), path.Contains("cbbo", StringComparison.Ordinal)
                    ? await ArchiveFile.OpenAsync(path, DayFileFormats.Cbbo1Min.RecordSchema).ConfigureAwait(false)
                    : await ArchiveFile.OpenAsync(path, DayFileFormats.Bbo1Min.RecordSchema).ConfigureAwait(false));
            }

            double parquetOpenMs = opened.Elapsed.TotalMilliseconds;
            long heapParquet = Heap();
            report.AppendLine(Invariant($"Opening every file: parquet, {parquet.Count} files in {parquetOpenMs:N0} ms, keeping {(heapParquet - heapBefore) / 1048576.0:N1} MB of heap.")).AppendLine();
            foreach(string layout in new[] { "dbn-by-day", "dbn-by-symbol" })
            {
                long heapBeforeLayout = Heap();
                opened.Restart();
                Dictionary<string, DbnArchiveReader> readers = new(StringComparer.Ordinal);
                foreach(string path in Directory.EnumerateFiles(Path.Combine(settings.WorkFolder, layout), "*" + DbnArchiveFile.Extension, SearchOption.AllDirectories))
                {
                    readers.Add(Path.GetFileNameWithoutExtension(path), await DbnArchiveReader.OpenAsync(path, cancellationToken).ConfigureAwait(false));
                }

                layouts.Add(layout, readers);
                report.AppendLine(Invariant($"Opening every file: {layout}, {readers.Count} files in {opened.Elapsed.TotalMilliseconds:N0} ms, keeping {(Heap() - heapBeforeLayout) / 1048576.0:N1} MB of heap.")).AppendLine();
            }

            report.AppendLine("| Archive | Order | Readers | Pass | Mean | p50 | p99 | Reads/s | Allocated a read |");
            report.AppendLine("|---|---|--:|---|--:|--:|--:|--:|--:|");
            long mismatches = 0;
            foreach(int readers in settings.QueryParallelism)
            {
                foreach(string order in new[] { "random", "sequential" })
                {
                    int seed = settings.Seed + (readers * 7919) + (order == "random" ? 0 : 1);
                    List<(SyntheticContract Contract, DateTime Day)> queries = order == "random"
                        ? QueryStep.PickRandom(settings, market, settings.RandomQueries, seed)
                        : QueryStep.PickSequential(settings, market, settings.SequentialQueries, seed);
                    foreach(string archive in new[] { "parquet", "dbn-by-day", "dbn-by-symbol" })
                    {
                        foreach(bool repeat in new[] { false, true })
                        {
                            string line = await TimePassAsync(archive, order, readers, repeat, queries, (contract, day, ct) => ReadAsync(archive, parquet, layouts, contract, day, ct), cancellationToken).ConfigureAwait(false);
                            report.AppendLine(line);
                            Console.WriteLine(line);
                        }
                    }

                    foreach(string layout in layouts.Keys)
                    {
                        foreach((SyntheticContract contract, DateTime day) in queries)
                        {
                            IRecord[] read = await ReadAsync(layout, parquet, layouts, contract, day, cancellationToken).ConfigureAwait(false);
                            if(read == null || !QueryStep.Matches(read, market.CreateRecords(contract, day), contract.Symbol))
                            {
                                ++mismatches;
                            }
                        }
                    }
                }
            }

            report.AppendLine().AppendLine(Invariant($"Every DBN read checked against the generated records: {mismatches} mismatched."));
            foreach(DbnArchiveReader reader in layouts.Values.SelectMany(readers => readers.Values))
            {
                reader.Dispose();
            }

            foreach(object reader in parquet.Values)
            {
                await ((IAsyncDisposable)reader).DisposeAsync().ConfigureAwait(false);
            }

            string reportPath = Path.Combine(settings.ResultsFolder, "dbn-archive-probe.md");
            File.WriteAllText(reportPath, report.ToString());
            Console.WriteLine(report.ToString());
            Console.WriteLine(Invariant($"Written to {reportPath}"));
        }

        /// <summary>
        /// Writes one DBN archive file per dataset, schema, group and month from a cache of day files, its blocks sorted by day then symbol,
        /// or by symbol then day
        /// </summary>
        private static async Task<(int Files, long DayFiles, long BytesIn, long BytesOut)> BuildAsync(string dayFilesRoot, string dbnRoot, bool byDay, CancellationToken cancellationToken)
        {
            var groups = Directory.EnumerateFiles(dayFilesRoot, "*.dbn.zst", SearchOption.AllDirectories)
                .Select(path => (Path: path, Parsed: Parse(dayFilesRoot, path)))
                .GroupBy(file => Invariant($"{file.Parsed.Dataset}_{file.Parsed.Schema}_{ArchiveGroup.Of(file.Parsed.Dataset, file.Parsed.Symbol)}_{file.Parsed.Date:yyyy-MM}"), StringComparer.Ordinal);
            int files = 0;
            long dayFiles = 0;
            long bytesIn = 0;
            long bytesOut = 0;
            foreach(var group in groups)
            {
                var first = group.First().Parsed;
                string folder = Path.Combine(dbnRoot, first.Dataset, first.Schema, first.Date.ToString("yyyy", null), first.Date.ToString("MM", null));
                Directory.CreateDirectory(folder);
                string target = Path.Combine(folder, group.Key + DbnArchiveFile.Extension);
                FileStream stream = new(target, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
                await using(stream.ConfigureAwait(false))
                {
                    DbnArchiveOrder order = byDay ? DbnArchiveOrder.ByDayThenSymbol : DbnArchiveOrder.BySymbolThenDay;
                    var sorted = group.Order(Comparer<(string Path, (string Dataset, string Schema, string Symbol, DateTime Date) Parsed)>.Create((a, b) => DbnArchiveOrders.Compare(order, a.Parsed.Symbol, a.Parsed.Date.Day, b.Parsed.Symbol, b.Parsed.Date.Day)));
                    await DbnArchiveFile.WriteAsync(stream, group.Key, order, ReadBlocksAsync(sorted.Select(file => (file.Path, file.Parsed.Symbol, file.Parsed.Date, file.Parsed.Schema)), cancellationToken), cancellationToken).ConfigureAwait(false);
                    bytesOut += stream.Length;
                }

                ++files;
                dayFiles += group.Count();
                bytesIn += group.Sum(file => new FileInfo(file.Path).Length);
            }

            return (files, dayFiles, bytesIn, bytesOut);
        }

        private static async IAsyncEnumerable<DbnArchiveBlock> ReadBlocksAsync(IEnumerable<(string Path, string Symbol, DateTime Date, string Schema)> files, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach((string path, string symbol, DateTime date, string schema) in files)
            {
                byte[] bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
                int records = schema == "cbbo-1m"
                    ? (await DayFile.ReadAsync(path, DayFileFormats.Cbbo1Min, cancellationToken).ConfigureAwait(false)).Length
                    : (await DayFile.ReadAsync(path, DayFileFormats.Bbo1Min, cancellationToken).ConfigureAwait(false)).Length;
                yield return new DbnArchiveBlock(symbol, date.Day, records, bytes);
            }
        }

        /// <summary>
        /// Reads a day file's dataset and schema from its folders, <c>dataset/schema/yyyy/MM/dd/</c>, and its symbol and day from its name
        /// </summary>
        private static (string Dataset, string Schema, string Symbol, DateTime Date) Parse(string root, string path)
        {
            string[] parts = Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar);
            if(parts.Length != 6 || !DayFileName.TryParse(parts[5], CacheMetadata.UtcCutoff, out string symbol, out DateTime date))
            {
                throw new InvalidDataException(Invariant($"{path} is no day file in a day folder."));
            }

            return (parts[0], parts[1], symbol, date);
        }

        /// <summary>
        /// Gets the probe's key of a group-month from a Parquet archive file's name: its dataset, schema, group and month
        /// </summary>
        private static string KeyOfName(string fileName)
        {
            // <dataset>_<schema>_<group>_<yyyy-MM>.<cutoff>_<built>.full.parquet
            return fileName[..fileName.IndexOf(".UTC_", StringComparison.Ordinal)];
        }

        private static string Key(SyntheticContract contract, DateTime day)
        {
            string dataset = SyntheticMarket.GetDataset(contract.Instrument);
            return Invariant($"{dataset}_{SyntheticMarket.GetSchema(contract.Instrument)}_{ArchiveGroup.Of(dataset, contract.Symbol)}_{day:yyyy-MM}");
        }

        private static async Task<IRecord[]> ReadAsync(string archive, Dictionary<string, object> parquet, Dictionary<string, Dictionary<string, DbnArchiveReader>> layouts, SyntheticContract contract, DateTime day, CancellationToken cancellationToken)
        {
            string key = Key(contract, day);
            bool option = contract.Instrument.Kind == InstrumentKind.Option;
            if(archive == "parquet")
            {
                return option
                    ? await ((ArchiveFileReader<ICbboRecord, CbboRecordDbn>)parquet[key]).ReadSymbolDayAsync(contract.Symbol, day).ConfigureAwait(false)
                    : await ((ArchiveFileReader<IBboRecord, BboRecordDbn>)parquet[key]).ReadSymbolDayAsync(contract.Symbol, day).ConfigureAwait(false);
            }

            Dictionary<string, DbnArchiveReader> dbn = layouts[archive];
            return option
                ? await dbn[key].ReadSymbolDayAsync(DayFileFormats.Cbbo1Min, contract.Symbol, day.Day, cancellationToken).ConfigureAwait(false)
                : await dbn[key].ReadSymbolDayAsync(DayFileFormats.Bbo1Min, contract.Symbol, day.Day, cancellationToken).ConfigureAwait(false);
        }

        private static async Task<string> TimePassAsync(string archive, string order, int readers, bool repeat, List<(SyntheticContract Contract, DateTime Day)> queries, Func<SyntheticContract, DateTime, CancellationToken, Task<IRecord[]>> read, CancellationToken cancellationToken)
        {
            double[] latencies = new double[queries.Count];
            long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
            Stopwatch wall = Stopwatch.StartNew();
            ParallelOptions options = new() { MaxDegreeOfParallelism = readers, CancellationToken = cancellationToken };
            await Parallel.ForEachAsync(Enumerable.Range(0, queries.Count), options, async (index, ct) =>
            {
                long started = Stopwatch.GetTimestamp();
                IRecord[] records = await read(queries[index].Contract, queries[index].Day, ct).ConfigureAwait(false);
                latencies[index] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if(records == null)
                {
                    throw new InvalidDataException(Invariant($"{archive} does not hold {queries[index].Contract.Symbol} {queries[index].Day:yyyy-MM-dd}."));
                }
            }).ConfigureAwait(false);
            wall.Stop();
            double allocated = (GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore) / (double)queries.Count;
            Array.Sort(latencies);
            return Invariant($"| {archive} | {order} | {readers} | {(repeat ? "repeat" : "first")} | {latencies.Average():N2} ms | {QueryStep.Percentile(latencies, 0.50):N2} ms | {QueryStep.Percentile(latencies, 0.99):N2} ms | {queries.Count / wall.Elapsed.TotalSeconds:N0} | {allocated / 1024:N0} KB |");
        }

        private static long Heap()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            return GC.GetTotalMemory(forceFullCollection: true);
        }
    }
}
