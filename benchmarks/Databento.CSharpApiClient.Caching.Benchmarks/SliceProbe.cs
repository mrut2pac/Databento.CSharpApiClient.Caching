using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Archive.DbnPack;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.DataModel;

using Microsoft.Win32.SafeHandles;

using ZstdSharp;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// A probe of DbnPack blocks of part of a day (issue #67): each restored day file re-encoded as one block, today's layout, and as
    /// slices of 60, 30 and 15 minutes of <c>ts_recv</c>, each slice a DbnBlock of its own and the DBN header a block of its own. Each
    /// layout is one file of every day's blocks, a day's blocks side by side, kept open and read positionally as a DbnPack file is. It
    /// times whole-day reads and one-hour reads with 1 and 8 readers against the day files and Parquet, and gives the sizes.
    /// </summary>
    internal static class SliceProbe
    {
        /// <summary>
        /// Slice lengths in minutes; 1440 is today's one block a day
        /// </summary>
        private static readonly int[] SliceMinutes = (Environment.GetEnvironmentVariable("PROBE_SLICES") ?? "1440,60,30,15").Split(',').Select(int.Parse).ToArray();

        /// <summary>
        /// Where <c>ts_recv</c> sits in a CBBO or BBO record: after the 16-byte header, the price, the size and four one-byte fields
        /// </summary>
        private const int TsRecvOffset = 32;

        /// <summary>
        /// A DBN prelude with no metadata, put before a slice's records so the slice is DBN for <see cref="DbnBlock"/>
        /// </summary>
        private static readonly byte[] EmptyPrelude = { (byte)'D', (byte)'B', (byte)'N', 3, 0, 0, 0, 0 };

        /// <summary>
        /// Bytes an index entry takes in the proposed <c>DBNPK02</c>: today's 17 and a slice byte
        /// </summary>
        private const int EntryBytes = 18;

        /// <summary>
        /// Start of the hour a partial read asks for, in minutes after 00:00 UTC: 15:00 to 16:00 UTC, inside the US session all year
        /// </summary>
        private const int HourStartMinute = 15 * 60;

        public static async Task RunAsync(BenchmarkSettings settings, CancellationToken cancellationToken)
        {
            int reads = int.TryParse(Environment.GetEnvironmentVariable("PROBE_READS"), out int r) ? r : 2000;
            int maxDays = int.TryParse(Environment.GetEnvironmentVariable("PROBE_DAYS"), out int d) ? d : int.MaxValue;
            string schemaFilter = Environment.GetEnvironmentVariable("PROBE_SCHEMA");
            string parquetRoot = Environment.GetEnvironmentVariable("PROBE_PARQUET_ROOT");
            string folder = Path.Combine(settings.WorkFolder, "slices");
            Directory.CreateDirectory(folder);

            Random random = new(settings.Seed);
            List<Day> all = Directory.EnumerateFiles(settings.RestoredRoot, "*" + DayFileName.Extension, SearchOption.AllDirectories)
                .Select(path => Day.Of(settings.RestoredRoot, path))
                .Where(day => day != null && (schemaFilter == null || day.Schema == schemaFilter) && Format(day.Schema) != null)
                .OrderBy(day => day.Path, StringComparer.Ordinal)
                .ToList();
            List<Day> days = all.Count <= maxDays ? all : all.OrderBy(_ => random.Next()).Take(maxDays).OrderBy(day => day.Path, StringComparer.Ordinal).ToList();
            string schemas = string.Join(", ", days.Select(day => day.Dataset + " " + day.Schema).Distinct().Order(StringComparer.Ordinal));
            Console.WriteLine(Invariant($"{days.Count:N0} of {all.Count:N0} day files ({schemas}); encoding {SliceMinutes.Length} layouts"));

            // every layout written in one pass over the day files, every day's slices checked to give back its exact DBN
            Layout[] layouts = SliceMinutes.Select(minutes => new Layout(minutes, Path.Combine(folder, Invariant($"{string.Join("+", days.Select(day => day.Schema).Distinct())}-{minutes}.bin")))).ToArray();
            long nonMonotonicDays = 0;
            long mismatches = 0;
            Stopwatch encoding = Stopwatch.StartNew();
            await Parallel.ForEachAsync(days, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cancellationToken }, async (day, ct) =>
            {
                byte[] dbn = Decompress(await File.ReadAllBytesAsync(day.Path, ct).ConfigureAwait(false));
                Records records = Records.Of(dbn);
                day.DbnLength = dbn.Length;
                day.RecordCount = records.Count;
                day.FirstTsRecv = records.Count > 0 ? records.TsRecv(dbn, 0) : 0;
                day.LastTsRecv = records.Count > 0 ? records.TsRecv(dbn, records.Count - 1) : 0;
                if(!records.Monotonic)
                {
                    Interlocked.Increment(ref nonMonotonicDays);
                }

                foreach(Layout layout in layouts)
                {
                    Block[] blocks = Encode(dbn, records, day.Date, layout.Minutes);
                    if(!Decode(blocks.Select(block => block.Bytes).ToArray()).AsSpan().SequenceEqual(dbn))
                    {
                        Interlocked.Increment(ref mismatches);
                    }

                    layout.Append(day, blocks);
                }
            }).ConfigureAwait(false);
            encoding.Stop();
            foreach(Layout layout in layouts)
            {
                layout.Open();
            }

            Console.WriteLine(Invariant($"Encoded in {encoding.Elapsed.TotalSeconds:N0} s; {mismatches} layouts of days differ from their DBN; {nonMonotonicDays} days not in ts_recv order"));

            StringBuilder report = new();
            report.AppendLine(Invariant($"# DbnPack slices: {schemas}")).AppendLine();
            report.AppendLine(Invariant($"{days.Count:N0} symbol-days of real data ({all.Count:N0} restored), from {days.Min(day => day.Date):yyyy-MM-dd} to {days.Max(day => day.Date):yyyy-MM-dd}, each re-encoded as one DbnBlock (today's layout) and as slices of {string.Join(", ", SliceMinutes.Skip(1))} minutes of `ts_recv` from 00:00 UTC. A slice is a DbnBlock of its records alone, delta and zstd frame restarted; the day's DBN header is a block of its own; only slices with records get a block. A record earlier than the one before it stays in that one's slice, so the slices always concatenate to the day's DBN. Encoded in {encoding.Elapsed.TotalSeconds:N0} s; {mismatches} day layouts differ from their day file's DBN; {nonMonotonicDays} days are not in `ts_recv` order.")).AppendLine();

            // sizes
            string[] parquetFiles = parquetRoot != null && Directory.Exists(parquetRoot)
                ? ArchiveFileName.ListArchiveFiles(parquetRoot, SearchOption.AllDirectories).Where(path => path.EndsWith(ArchiveFileName.ParquetExtension, StringComparison.Ordinal)).ToArray()
                : Array.Empty<string>();
            report.AppendLine("## Sizes").AppendLine();
            long zst = days.Sum(day => new FileInfo(day.Path).Length);
            long dbnTotal = days.Sum(day => day.DbnLength);
            long whole = layouts[0].BlockBytes + (layouts[0].Entries * EntryBytes);
            report.AppendLine(Invariant($"{dbnTotal / 1e6:N1} MB of DBN, {dbnTotal / (double)days.Count / 1e3:N1} KB and {days.Average(day => day.RecordCount):N0} records a symbol-day on average. Index bytes at {EntryBytes} an entry.")).AppendLine();
            report.AppendLine("| Form | Blocks a day | Bytes | Of DBN | Of one block a day | Bytes a day |");
            report.AppendLine("|---|--:|--:|--:|--:|--:|");
            report.AppendLine(Invariant($"| `.dbn.zst` day files | 1 | {zst / 1e6:N1} MB | {zst / (double)dbnTotal:P1} | {zst / (double)whole:P1} | {zst / (double)days.Count:N0} |"));
            foreach(Layout layout in layouts)
            {
                long bytes = layout.BlockBytes + (layout.Entries * EntryBytes);
                report.AppendLine(Invariant($"| {layout.Name} | {layout.Entries / (double)days.Count:N1} | {bytes / 1e6:N1} MB | {bytes / (double)dbnTotal:P1} | {bytes / (double)whole:P1} | {bytes / (double)days.Count:N0} |"));
            }

            if(parquetFiles.Length > 0 && maxDays == int.MaxValue)
            {
                long parquet = parquetFiles.Sum(path => new FileInfo(path).Length);
                report.AppendLine(Invariant($"| Parquet month files ({parquetFiles.Length:N0}, full and delta) | | {parquet / 1e6:N1} MB | {parquet / (double)dbnTotal:P1} | {parquet / (double)whole:P1} | {parquet / (double)days.Count:N0} |"));
            }

            Day[] small = days.Where(day => day.DbnLength < 1_000_000).OrderBy(day => day.DbnLength).ToArray();
            report.AppendLine().AppendLine(Invariant($"### Symbol-days under 1 MB of DBN ({small.Length:N0} of {days.Count:N0})")).AppendLine();
            report.AppendLine(Invariant($"A full day of cbbo-1s is one record a second the contract is quoted: {days.Max(day => day.RecordCount):N0} at most here.")).AppendLine();
            report.AppendLine("| Symbol | Day | Records | DBN | First `ts_recv` | Last `ts_recv` |");
            report.AppendLine("|---|---|--:|--:|---|---|");
            foreach(Day day in small)
            {
                report.AppendLine(Invariant($"| {day.Symbol} | {day.Date:yyyy-MM-dd} ({day.Date:ddd}) | {day.RecordCount:N0} | {day.DbnLength / 1e3:N0} KB | {Clock(day.FirstTsRecv)} | {Clock(day.LastTsRecv)} |"));
            }

            // opened as the cached client keeps them: open for the whole run
            Dictionary<string, object> fulls = await OpenMonthsAsync(parquetFiles.Where(path => path.EndsWith(".full" + ArchiveFileName.ParquetExtension, StringComparison.Ordinal)).ToArray()).ConfigureAwait(false);
            Dictionary<string, object> deltas = await OpenMonthsAsync(parquetFiles.Where(path => !path.EndsWith(".full" + ArchiveFileName.ParquetExtension, StringComparison.Ordinal)).ToArray()).ConfigureAwait(false);
            bool parquetOn = fulls.Count > 0;

            Day[] sample = Enumerable.Range(0, reads).Select(_ => days[random.Next(days.Count)]).ToArray();
            DateTime[] hours = sample.Select(day => day.Date.AddMinutes(HourStartMinute)).ToArray();

            // every way of reading checked against the day file's records before anything is timed
            long readMismatches = 0;
            foreach(Day day in sample.Take(Math.Min(sample.Length, 500)))
            {
                IRecord[] expected = await ReadDayFileAsync(day).ConfigureAwait(false);
                DateTime from = day.Date.AddMinutes(HourStartMinute);
                string[] expectedDay = Describe(expected);
                string[] expectedHour = Describe(InHour(expected, from));
                List<string[]> dayReads = new();
                List<string[]> hourReads = new();
                foreach(Layout layout in layouts)
                {
                    dayReads.Add(Describe(await layout.ReadDayAsync(day, parallel: false).ConfigureAwait(false)));
                    dayReads.Add(Describe(await layout.ReadDayAsync(day, parallel: true).ConfigureAwait(false)));
                    hourReads.Add(Describe(await layout.ReadHourAsync(day, from, parallel: false).ConfigureAwait(false)));
                    hourReads.Add(Describe(await layout.ReadHourAsync(day, from, parallel: true).ConfigureAwait(false)));
                }

                if(parquetOn)
                {
                    IRecord[] fromParquet = await ReadParquetAsync(fulls, deltas, day).ConfigureAwait(false);
                    dayReads.Add(Describe(fromParquet));
                    hourReads.Add(Describe(InHour(fromParquet, from)));
                }

                if(dayReads.Any(read => !read.SequenceEqual(expectedDay)) || hourReads.Any(read => !read.SequenceEqual(expectedHour)))
                {
                    ++readMismatches;
                }
            }

            Console.WriteLine(Invariant($"{readMismatches} of {Math.Min(sample.Length, 500)} days read differently"));

            List<(string Name, Func<int, Task<IRecord[]>> Read)> dayRows = new()
            {
                ("`.dbn.zst` day file", i => ReadDayFileAsync(sample[i])),
            };
            if(parquetOn)
            {
                dayRows.Add(("Parquet month file, kept open", i => ReadParquetAsync(fulls, deltas, sample[i])));
            }

            dayRows.Add((layouts[0].Name, i => layouts[0].ReadDayAsync(sample[i], parallel: false)));
            foreach(Layout layout in layouts.Skip(1))
            {
                dayRows.Add((layout.Name + ", one thread", i => layout.ReadDayAsync(sample[i], parallel: false)));
                dayRows.Add((layout.Name + ", slices in parallel", i => layout.ReadDayAsync(sample[i], parallel: true)));
            }

            List<(string Name, Func<int, Task<IRecord[]>> Read)> hourRows = new();
            if(parquetOn)
            {
                hourRows.Add(("Parquet month file, the day read and filtered", async i => InHour(await ReadParquetAsync(fulls, deltas, sample[i]).ConfigureAwait(false), hours[i])));
            }

            hourRows.Add((layouts[0].Name + ", the hour's records parsed", i => layouts[0].ReadHourAsync(sample[i], hours[i], parallel: false)));
            foreach(Layout layout in layouts.Skip(1))
            {
                hourRows.Add((layout.Name + ", its slices, one thread", i => layout.ReadHourAsync(sample[i], hours[i], parallel: false)));
                hourRows.Add((layout.Name + ", its slices in parallel", i => layout.ReadHourAsync(sample[i], hours[i], parallel: true)));
            }

            report.AppendLine().AppendLine("## Whole-day reads").AppendLine();
            report.AppendLine(Invariant($"{reads:N0} random symbol-days a pass, the same in every row, timed on a second pass after an untimed one, so from a warm file cache. A read gives back the day's parsed records: one positional read of the day's blocks from the layout's file kept open, decoding, parsing. In parallel, each slice is decoded and parsed in a task of its own. {readMismatches} of {Math.Min(sample.Length, 500):N0} days checked read differently in any row, whole-day or hour.")).AppendLine();
            report.AppendLine("| Read | Readers | Mean | p50 | p99 | Reads/s |");
            report.AppendLine("|---|--:|--:|--:|--:|--:|");
            Dictionary<string, double[]> oneReader = new(StringComparer.Ordinal);
            foreach(int readers in new[] { 1, 8 })
            {
                foreach((string name, Func<int, Task<IRecord[]>> read) in dayRows)
                {
                    (string line, double[] latencies) = await TimeAsync(name, readers, sample.Length, read).ConfigureAwait(false);
                    report.AppendLine(line);
                    if(readers == 1)
                    {
                        oneReader[name] = latencies;
                    }
                }
            }

            report.AppendLine().AppendLine("### By the size of a day, one reader").AppendLine();
            report.AppendLine("Mean whole-day read time by the symbol-day's DBN size, uncompressed.").AppendLine();
            (string Name, long From, long To)[] buckets =
            {
                ("< 64 KB", 0, 64_000),
                ("64-256 KB", 64_000, 256_000),
                ("256 KB-1 MB", 256_000, 1_000_000),
                ("1-4 MB", 1_000_000, 4_000_000),
                (">= 4 MB", 4_000_000, long.MaxValue),
            };
            (string Name, long From, long To)[] used = buckets.Where(bucket => sample.Any(day => day.DbnLength >= bucket.From && day.DbnLength < bucket.To)).ToArray();
            report.AppendLine("| Read | " + string.Join(" | ", used.Select(bucket => Invariant($"{bucket.Name} ({sample.Count(day => day.DbnLength >= bucket.From && day.DbnLength < bucket.To):N0})"))) + " |");
            report.AppendLine("|---|" + string.Concat(used.Select(_ => "--:|")));
            foreach((string name, double[] latencies) in oneReader)
            {
                IEnumerable<string> cells = used.Select(bucket =>
                {
                    double[] picked = Enumerable.Range(0, sample.Length).Where(i => sample[i].DbnLength >= bucket.From && sample[i].DbnLength < bucket.To).Select(i => latencies[i]).ToArray();
                    return Invariant($"{picked.Average():N3} ms");
                });
                report.AppendLine(Invariant($"| {name} | {string.Join(" | ", cells)} |"));
            }

            report.AppendLine().AppendLine("## One-hour reads").AppendLine();
            report.AppendLine(Invariant($"The same days, each asked for 15:00 to 16:00 UTC, its records parsed. From one block, the whole day is decoded and only the hour's records parsed; from slices, only the slices the hour covers are read, decoded and parsed. Parquet has no time filter in the archive reader, so its day is read and filtered.")).AppendLine();
            report.AppendLine("| Read | Readers | Mean | p50 | p99 | Reads/s |");
            report.AppendLine("|---|--:|--:|--:|--:|--:|");
            foreach(int readers in new[] { 1, 8 })
            {
                foreach((string name, Func<int, Task<IRecord[]>> read) in hourRows)
                {
                    report.AppendLine((await TimeAsync(name, readers, sample.Length, read).ConfigureAwait(false)).Line);
                }
            }

            report.AppendLine().AppendLine("## Decoding alone, one reader").AppendLine();
            report.AppendLine("The whole-day reads without the parsing: the blocks read and decoded to DBN only, to show which part of a read the slices change.").AppendLine();
            report.AppendLine("| Decode | Readers | Mean | p50 | p99 | Reads/s |");
            report.AppendLine("|---|--:|--:|--:|--:|--:|");
            foreach(Layout layout in layouts)
            {
                report.AppendLine((await TimeAsync(layout.Name + ", one thread", 1, sample.Length, async i => { await layout.DecodeDayAsync(sample[i], parallel: false).ConfigureAwait(false); return null; }).ConfigureAwait(false)).Line);
                if(layout.Minutes != 1440)
                {
                    report.AppendLine((await TimeAsync(layout.Name + ", slices in parallel", 1, sample.Length, async i => { await layout.DecodeDayAsync(sample[i], parallel: true).ConfigureAwait(false); return null; }).ConfigureAwait(false)).Line);
                }
            }

            foreach(object reader in fulls.Values.Concat(deltas.Values))
            {
                await ((IAsyncDisposable)reader).DisposeAsync().ConfigureAwait(false);
            }

            foreach(Layout layout in layouts)
            {
                layout.Dispose();
            }

            Directory.CreateDirectory(settings.ResultsFolder);
            string reportPath = Path.Combine(settings.ResultsFolder, "slice-probe.md");
            File.WriteAllText(reportPath, report.ToString());
            Console.WriteLine(report.ToString());
            Console.WriteLine(Invariant($"Written to {reportPath}"));
        }

        /// <summary>
        /// Encodes a day: one block of its DBN for 1440 minutes, else its header as a zstd block, then a DbnBlock of each slice's records
        /// </summary>
        private static Block[] Encode(byte[] dbn, Records records, DateTime date, int minutes)
        {
            if(minutes == 1440)
            {
                return new[] { new Block(0, DbnBlock.FromDbn(dbn), records.Count) };
            }

            List<Block> blocks = new() { new Block(-1, DbnBlock.FromDbn(dbn.AsSpan(0, records.Start).ToArray()), 0) };
            long dayStart = (date - DateTime.UnixEpoch).Ticks * 100;
            long sliceNs = minutes * 60_000_000_000L;
            int last = (1440 / minutes) - 1;
            int current = -1;
            int first = 0;
            for(int i = 0; i <= records.Count; ++i)
            {
                int slice = i == records.Count ? int.MaxValue : Math.Clamp((int)Math.Max(0, (records.TsRecv(dbn, i) - dayStart) / sliceNs), 0, last);
                if(i == records.Count || slice > current)
                {
                    if(i > first)
                    {
                        byte[] piece = new byte[EmptyPrelude.Length + ((i - first) * records.Size)];
                        EmptyPrelude.CopyTo(piece, 0);
                        dbn.AsSpan(records.Start + (first * records.Size), (i - first) * records.Size).CopyTo(piece.AsSpan(EmptyPrelude.Length));
                        blocks.Add(new Block(current, DbnBlock.FromDbn(piece), i - first));
                    }

                    current = slice;
                    first = i;
                }
            }

            return blocks.ToArray();
        }

        /// <summary>
        /// Decodes a day's blocks back to its DBN, in order
        /// </summary>
        private static byte[] Decode(byte[][] blocks)
        {
            if(blocks.Length == 1)
            {
                return DbnBlock.ToDbn(blocks[0]);
            }

            using MemoryStream dbn = new();
            dbn.Write(DbnBlock.ToDbn(blocks[0]));
            foreach(byte[] block in blocks.Skip(1))
            {
                dbn.Write(DbnBlock.ToDbn(block).AsSpan(EmptyPrelude.Length));
            }

            return dbn.ToArray();
        }

        private static DayFileFormat<ICbboRecord, DataModel.Dbn.CbboRecordDbn> CbboFormat(string schema)
        {
            return schema == "cbbo-1s" ? DayFileFormats.Cbbo1Sec : DayFileFormats.Cbbo1Min;
        }

        private static string Format(string schema)
        {
            return schema is "cbbo-1s" or "cbbo-1m" or "bbo-1m" ? schema : null;
        }

        private static async Task<IRecord[]> ParseAsync(string schema, byte[] dbn)
        {
            List<IRecord> records = new();
            using MemoryStream stream = new(dbn, writable: false);
            if(schema.StartsWith("cbbo", StringComparison.Ordinal))
            {
                await foreach(IRecord record in CbboFormat(schema).ReadDbn(stream, CancellationToken.None).ConfigureAwait(false))
                {
                    records.Add(record);
                }
            }
            else
            {
                await foreach(IRecord record in DayFileFormats.Bbo1Min.ReadDbn(stream, CancellationToken.None).ConfigureAwait(false))
                {
                    records.Add(record);
                }
            }

            return records.ToArray();
        }

        private static async Task<IRecord[]> ReadDayFileAsync(Day day)
        {
            return day.Schema.StartsWith("cbbo", StringComparison.Ordinal)
                ? await DayFile.ReadAsync(day.Path, CbboFormat(day.Schema), CancellationToken.None).ConfigureAwait(false)
                : await DayFile.ReadAsync(day.Path, DayFileFormats.Bbo1Min, CancellationToken.None).ConfigureAwait(false);
        }

        private static async Task<IRecord[]> ReadParquetAsync(Dictionary<string, object> fulls, Dictionary<string, object> deltas, Day day)
        {
            string key = Invariant($"{day.Dataset}_{day.Schema}_{ArchiveGroup.Of(day.Dataset, day.Symbol)}_{day.Date:yyyy-MM}");
            if(deltas.TryGetValue(key, out object delta))
            {
                IRecord[] fromDelta = await ReadMonthAsync(delta, day).ConfigureAwait(false);
                if(fromDelta != null)
                {
                    return fromDelta;
                }
            }

            return await ReadMonthAsync(fulls[key], day).ConfigureAwait(false);
        }

        private static async Task<IRecord[]> ReadMonthAsync(object reader, Day day)
        {
            return day.Schema.StartsWith("cbbo", StringComparison.Ordinal)
                ? await ((IArchiveFileReader<DataModel.Dbn.CbboRecordDbn>)reader).ReadSymbolDayAsync(day.Symbol, day.Date).ConfigureAwait(false)
                : await ((IArchiveFileReader<DataModel.Dbn.BboRecordDbn>)reader).ReadSymbolDayAsync(day.Symbol, day.Date).ConfigureAwait(false);
        }

        private static async Task<Dictionary<string, object>> OpenMonthsAsync(string[] files)
        {
            Dictionary<string, object> readers = new(StringComparer.Ordinal);
            foreach(string path in files)
            {
                string name = Path.GetFileName(path);
                string key = name[..name.IndexOf(".UTC_", StringComparison.Ordinal)];
                readers[key] = name.Contains("_cbbo-1s_", StringComparison.Ordinal)
                    ? await ArchiveFileOpener.OpenAsync(path, DayFileFormats.Cbbo1Sec).ConfigureAwait(false)
                    : name.Contains("_cbbo-1m_", StringComparison.Ordinal)
                    ? await ArchiveFileOpener.OpenAsync(path, DayFileFormats.Cbbo1Min).ConfigureAwait(false)
                    : await ArchiveFileOpener.OpenAsync(path, DayFileFormats.Bbo1Min).ConfigureAwait(false);
            }

            return readers;
        }

        private static IRecord[] InHour(IRecord[] records, DateTime from)
        {
            DateTime to = from.AddHours(1);
            return records.Where(record =>
            {
                DateTime? ts = record is ICbboRecord cbbo ? cbbo.TsReceivedUtc : ((IBboRecord)record).TsReceivedUtc;
                return ts >= from && ts < to;
            }).ToArray();
        }

        private static string Clock(long ns)
        {
            return ns == 0 ? "-" : DateTime.UnixEpoch.AddTicks(ns / 100).ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        }

        private static string[] Describe(IRecord[] records)
        {
            return records.Select(record => record.ToString()).ToArray();
        }

        private static byte[] Decompress(byte[] compressed)
        {
            using MemoryStream source = new(compressed, writable: false);
            using DecompressionStream zstd = new(source);
            using MemoryStream target = new();
            zstd.CopyTo(target);
            return target.ToArray();
        }

        private static async Task<(string Line, double[] Latencies)> TimeAsync(string name, int readers, int count, Func<int, Task<IRecord[]>> read)
        {
            double[] latencies = new double[count];
            Stopwatch wall = new();
            foreach(bool timed in new[] { false, true })
            {
                wall.Restart();
                await Parallel.ForEachAsync(Enumerable.Range(0, count), new ParallelOptions { MaxDegreeOfParallelism = readers }, async (i, _) =>
                {
                    long started = Stopwatch.GetTimestamp();
                    await read(i).ConfigureAwait(false);
                    latencies[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                }).ConfigureAwait(false);
                wall.Stop();
            }

            double[] sorted = latencies.Order().ToArray();
            string line = Invariant($"| {name} | {readers} | {sorted.Average():N3} ms | {sorted[sorted.Length / 2]:N3} ms | {sorted[(int)(sorted.Length * 0.99)]:N3} ms | {count / wall.Elapsed.TotalSeconds:N0} |");
            Console.WriteLine(line);
            return (line, latencies);
        }

        /// <summary>
        /// The records of a day's DBN: where they start, their size and count, and whether their <c>ts_recv</c> never goes back
        /// </summary>
        private sealed record Records(int Start, int Size, int Count, bool Monotonic)
        {
            public static Records Of(byte[] dbn)
            {
                int start = 8 + (int)BinaryPrimitives.ReadUInt32LittleEndian(dbn.AsSpan(4));
                int size = dbn.Length > start ? dbn[start] * 4 : 0;
                int count = size == 0 ? 0 : (dbn.Length - start) / size;
                bool monotonic = true;
                for(int i = 1; i < count && monotonic; ++i)
                {
                    monotonic = Read(dbn, start, size, i) >= Read(dbn, start, size, i - 1);
                }

                return new Records(start, size, count, monotonic);
            }

            public long TsRecv(ReadOnlySpan<byte> dbn, int index)
            {
                return Read(dbn, this.Start, this.Size, index);
            }

            public static long Read(ReadOnlySpan<byte> dbn, int start, int size, int index)
            {
                return (long)BinaryPrimitives.ReadUInt64LittleEndian(dbn[(start + (index * size) + TsRecvOffset)..]);
            }
        }

        /// <param name="Slice">The slice's number from 00:00 UTC, or -1 for the header's block</param>
        private sealed record Block(int Slice, byte[] Bytes, int RecordCount);

        private readonly record struct Entry(int Slice, long Offset, int Length, int RecordCount);

        /// <summary>
        /// One layout's file: every day's blocks, a day's side by side, and the index of where each sits, kept in memory
        /// </summary>
        private sealed class Layout : IDisposable
        {
            private readonly string path;

            private readonly object gate = new();

            private readonly FileStream writer;

            private readonly ConcurrentDictionary<Day, Entry[]> index = new();

            private SafeFileHandle handle;

            public Layout(int minutes, string path)
            {
                this.Minutes = minutes;
                this.path = path;
                this.writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            }

            public int Minutes { get; }

            public string Name => this.Minutes == 1440 ? "DbnPack, one block a day" : Invariant($"DbnPack, {this.Minutes}-minute slices");

            public long BlockBytes { get; private set; }

            public long Entries { get; private set; }

            public void Append(Day day, Block[] blocks)
            {
                lock(this.gate)
                {
                    Entry[] entries = new Entry[blocks.Length];
                    for(int i = 0; i < blocks.Length; ++i)
                    {
                        entries[i] = new Entry(blocks[i].Slice, this.writer.Position, blocks[i].Bytes.Length, blocks[i].RecordCount);
                        this.writer.Write(blocks[i].Bytes);
                        this.BlockBytes += blocks[i].Bytes.Length;
                    }

                    this.Entries += blocks.Length;
                    this.index[day] = entries;
                }
            }

            public void Open()
            {
                this.writer.Dispose();
                this.handle = File.OpenHandle(this.path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous | FileOptions.RandomAccess);
            }

            public async Task<IRecord[]> ReadDayAsync(Day day, bool parallel)
            {
                Entry[] entries = this.index[day];
                return await this.ReadAsync(day, entries, entries.Where(entry => entry.Slice >= 0).ToArray(), null, parallel).ConfigureAwait(false);
            }

            public async Task<IRecord[]> ReadHourAsync(Day day, DateTime from, bool parallel)
            {
                Entry[] entries = this.index[day];
                int firstSlice = HourStartMinute / this.Minutes;
                int lastSlice = (HourStartMinute + 59) / this.Minutes;

                // a record earlier than the one before it stays in that one's slice, so any later slice may hold some of the hour
                Entry[] covering = this.Minutes == 1440 ? entries : entries.Where(entry => entry.Slice >= firstSlice && entry.Slice <= lastSlice).ToArray();
                return await this.ReadAsync(day, entries, covering, from, parallel).ConfigureAwait(false);
            }

            public async Task DecodeDayAsync(Day day, bool parallel)
            {
                Entry[] entries = this.index[day];
                byte[] bytes = await this.ReadRangeAsync(entries[0].Offset, (int)(entries[^1].Offset + entries[^1].Length - entries[0].Offset)).ConfigureAwait(false);
                long origin = entries[0].Offset;
                if(parallel)
                {
                    await Task.WhenAll(entries.Select(entry => Task.Run(() => DbnBlock.ToDbn(bytes.AsSpan((int)(entry.Offset - origin), entry.Length)).Length))).ConfigureAwait(false);
                }
                else
                {
                    foreach(Entry entry in entries)
                    {
                        DbnBlock.ToDbn(bytes.AsSpan((int)(entry.Offset - origin), entry.Length));
                    }
                }
            }

            /// <summary>
            /// Reads blocks of a day and parses their records, in order, only those of the hour from <paramref name="from"/> when given
            /// </summary>
            private async Task<IRecord[]> ReadAsync(Day day, Entry[] entries, Entry[] wanted, DateTime? from, bool parallel)
            {
                if(wanted.Length == 0)
                {
                    return Array.Empty<IRecord>();
                }

                bool sliced = this.Minutes != 1440;
                if(!sliced)
                {
                    byte[] dbn = DbnBlock.ToDbn(await this.ReadRangeAsync(wanted[0].Offset, wanted[0].Length).ConfigureAwait(false));
                    int recordsStart = RecordsStart(dbn);
                    return await ParseAsync(day.Schema, from == null ? dbn : Window(dbn, recordsStart, dbn.AsSpan(0, recordsStart).ToArray(), from)).ConfigureAwait(false);
                }

                // the header's block sits just before the first slice's: read with the slices when they start there, else on its own
                long end = wanted[^1].Offset + wanted[^1].Length;
                bool together = wanted[0].Offset == entries[0].Offset + entries[0].Length;
                long start = together ? entries[0].Offset : wanted[0].Offset;
                byte[] bytes = await this.ReadRangeAsync(start, (int)(end - start)).ConfigureAwait(false);
                byte[] header = together
                    ? DbnBlock.ToDbn(bytes.AsSpan(0, entries[0].Length))
                    : DbnBlock.ToDbn(await this.ReadRangeAsync(entries[0].Offset, entries[0].Length).ConfigureAwait(false));
                Func<Entry, Task<IRecord[]>> one = entry =>
                {
                    byte[] decoded = DbnBlock.ToDbn(bytes.AsSpan((int)(entry.Offset - start), entry.Length));
                    return ParseAsync(day.Schema, Window(decoded, EmptyPrelude.Length, header, from));
                };
                IRecord[][] parts = parallel
                    ? await Task.WhenAll(wanted.Select(entry => Task.Run(() => one(entry)))).ConfigureAwait(false)
                    : await Sequential(wanted, one).ConfigureAwait(false);
                return parts.Length == 1 ? parts[0] : parts.SelectMany(part => part).ToArray();
            }

            private static async Task<IRecord[][]> Sequential(Entry[] entries, Func<Entry, Task<IRecord[]>> one)
            {
                IRecord[][] parts = new IRecord[entries.Length][];
                for(int i = 0; i < entries.Length; ++i)
                {
                    parts[i] = await one(entries[i]).ConfigureAwait(false);
                }

                return parts;
            }

            /// <summary>
            /// A DBN of <paramref name="header"/> and the records after <paramref name="recordsStart"/>, only those of the hour when one is given
            /// </summary>
            private static byte[] Window(byte[] decoded, int recordsStart, byte[] header, DateTime? from)
            {
                int size = decoded.Length > recordsStart ? decoded[recordsStart] * 4 : 1;
                int count = (decoded.Length - recordsStart) / size;
                int first = 0;
                int last = count;
                if(from != null)
                {
                    long lo = (from.Value - DateTime.UnixEpoch).Ticks * 100;
                    long hi = lo + 3_600_000_000_000L;
                    first = Lower(decoded, recordsStart, size, count, lo);
                    last = Lower(decoded, recordsStart, size, count, hi);
                }

                byte[] dbn = new byte[header.Length + ((last - first) * size)];
                header.CopyTo(dbn, 0);
                decoded.AsSpan(recordsStart + (first * size), (last - first) * size).CopyTo(dbn.AsSpan(header.Length));
                return dbn;
            }

            private static int RecordsStart(byte[] dbn)
            {
                return 8 + (int)BinaryPrimitives.ReadUInt32LittleEndian(dbn.AsSpan(4));
            }

            /// <summary>
            /// The first record whose <c>ts_recv</c> is at or after <paramref name="ns"/>, the records being in <c>ts_recv</c> order
            /// </summary>
            private static int Lower(byte[] dbn, int start, int size, int count, long ns)
            {
                int lo = 0;
                int hi = count;
                while(lo < hi)
                {
                    int mid = (lo + hi) / 2;
                    if(Records.Read(dbn, start, size, mid) < ns)
                    {
                        lo = mid + 1;
                    }
                    else
                    {
                        hi = mid;
                    }
                }

                return lo;
            }

            private async Task<byte[]> ReadRangeAsync(long offset, int length)
            {
                byte[] buffer = new byte[length];
                Memory<byte> rest = buffer;
                while(rest.Length > 0)
                {
                    int read = await RandomAccess.ReadAsync(this.handle, rest, offset, CancellationToken.None).ConfigureAwait(false);
                    rest = rest[read..];
                    offset += read;
                }

                return buffer;
            }

            public void Dispose()
            {
                this.writer.Dispose();
                this.handle?.Dispose();
            }
        }

        private sealed class Day
        {
            private Day(string path, string dataset, string schema, string symbol, DateTime date)
            {
                this.Path = path;
                this.Dataset = dataset;
                this.Schema = schema;
                this.Symbol = symbol;
                this.Date = date;
            }

            public string Path { get; }

            public string Dataset { get; }

            public string Schema { get; }

            public string Symbol { get; }

            public DateTime Date { get; }

            public long DbnLength { get; set; }

            public int RecordCount { get; set; }

            public long FirstTsRecv { get; set; }

            public long LastTsRecv { get; set; }

            public static Day Of(string root, string path)
            {
                string[] parts = System.IO.Path.GetRelativePath(root, path).Split(System.IO.Path.DirectorySeparatorChar);
                return parts.Length == 6 && DayFileName.TryParse(parts[5], CacheMetadata.UtcCutoff, out string symbol, out DateTime date)
                    ? new Day(path, parts[0], parts[1], symbol, date)
                    : null;
            }
        }
    }
}
