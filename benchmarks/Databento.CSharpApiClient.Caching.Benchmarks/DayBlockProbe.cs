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

using Databento.CSharpApiClient.Caching.Archive.DbnPack;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;

using Microsoft.Win32.SafeHandles;

using ZstdSharp;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// A probe of day files written as DbnBlocks (issue #71). Every restored cbbo day file is written again as a <c>.dbnblock</c> file, one
    /// block of the whole day, and, when slices are asked for, as a one-day DbnPack of the proposed <c>DBNPK02</c> layout (#83): the
    /// header's block, then a block per slice, an index and a trailer. It gives sizes and disk use at several zstd levels, times whole-day
    /// and partial-day reads with 1 and 8 readers, with today's block codec and a faster prototype (<see cref="FastBlock"/>), the save of a
    /// downloaded day, and a compaction into a month pack that copies blocks against one that re-encodes day files.
    /// </summary>
    internal static class DayBlockProbe
    {
        private const int TsRecvOffset = 32;

        private const int HeaderSlice = 127;

        private static readonly byte[] EmptyPrelude = { (byte)'D', (byte)'B', (byte)'N', 3, 0, 0, 0, 0 };

        private static readonly byte[] PackMagic = Encoding.ASCII.GetBytes("DBNPK02");

        public static async Task RunAsync(BenchmarkSettings settings, CancellationToken cancellationToken)
        {
            int reads = Env("PROBE_READS", 2000);
            int maxDays = Env("PROBE_DAYS", int.MaxValue);
            int sliceMinutes = Env("PROBE_SLICE", 15);
            int writeDays = Env("PROBE_WRITES", 300);
            int compactDays = Env("PROBE_COMPACT_DAYS", 3000);
            int[] levels = (Environment.GetEnvironmentVariable("PROBE_LEVELS") ?? "1,3,6,9,12,19").Split(',').Select(int.Parse).ToArray();
            string schema = Environment.GetEnvironmentVariable("PROBE_SCHEMA") ?? "cbbo-1s";
            DayFileFormat<ICbboRecord, CbboRecordDbn> format = schema == "cbbo-1s" ? DayFileFormats.Cbbo1Sec : DayFileFormats.Cbbo1Min;
            string folder = Path.Combine(settings.WorkFolder, "dayblock71");
            Random random = new(settings.Seed);

            List<Day> all = Directory.EnumerateFiles(settings.RestoredRoot, "*" + DayFileName.Extension, SearchOption.AllDirectories)
                .Select(path => Day.Of(settings.RestoredRoot, path))
                .Where(day => day != null && day.Schema == schema)
                .OrderBy(day => day.Path, StringComparer.Ordinal)
                .ToList();
            List<Day> days = all.Count <= maxDays ? all : all.OrderBy(_ => random.Next()).Take(maxDays).OrderBy(day => day.Path, StringComparer.Ordinal).ToList();
            Console.WriteLine(Invariant($"{days.Count:N0} of {all.Count:N0} {schema} day files"));
            Check();

            // every day written as a .dbnblock file and, sliced, as a one-day pack; every form checked to give back the day's exact DBN
            long mismatches = 0;
            long notIdentical = 0;
            ConcurrentDictionary<int, long> blockBytes = new();
            ConcurrentDictionary<int, long> blockDisk = new();
            ConcurrentDictionary<int, long> zstBytes = new();
            ConcurrentDictionary<int, long> zstDisk = new();
            ConcurrentDictionary<int, long> blockTicks = new();
            ConcurrentDictionary<int, long> zstTicks = new();
            bool sliced = sliceMinutes > 0 && sliceMinutes < 1440;
            Stopwatch encoding = Stopwatch.StartNew();
            await Parallel.ForEachAsync(days, new ParallelOptions { MaxDegreeOfParallelism = 20, CancellationToken = cancellationToken }, async (day, ct) =>
            {
                byte[] file = await File.ReadAllBytesAsync(day.Path, ct).ConfigureAwait(false);
                byte[] dbn = Decompress(file);
                day.DbnLength = dbn.Length;
                day.ZstLength = file.Length;
                day.RecordCount = RecordCount(dbn);
                byte[] block = DbnBlock.FromDbn(dbn);
                byte[] fast = FastBlock.FromDbn(dbn, 3);
                if(!fast.AsSpan().SequenceEqual(block))
                {
                    Interlocked.Increment(ref notIdentical);
                }

                if(!FastBlock.ToDbn(block).AsSpan().SequenceEqual(dbn) || !DbnBlock.ToDbn(block).AsSpan().SequenceEqual(dbn))
                {
                    Interlocked.Increment(ref mismatches);
                }

                day.BlockPath = Twin(folder, "whole", settings.RestoredRoot, day.Path, ".dbnblock");
                await WriteAllAsync(day.BlockPath, block).ConfigureAwait(false);
                day.BlockLength = block.Length;

                // the same DBN as standard zstd in one frame that states its size, which a reader can decompress straight into a buffer
                byte[] sized = Sized(dbn, 3);
                if(!Unwrap(sized).AsSpan().SequenceEqual(dbn))
                {
                    Interlocked.Increment(ref mismatches);
                }

                day.SizedPath = Twin(folder, "sized", settings.RestoredRoot, day.Path, DayFileName.Extension);
                await WriteAllAsync(day.SizedPath, sized).ConfigureAwait(false);
                day.SizedLength = sized.Length;
                if(sliced)
                {
                    byte[] pack = EncodePack(dbn, day.Date, sliceMinutes, out int blocks);
                    if(!DecodePack(pack, out _).AsSpan().SequenceEqual(dbn))
                    {
                        Interlocked.Increment(ref mismatches);
                    }

                    day.PackPath = Twin(folder, "sliced", settings.RestoredRoot, day.Path, ".dbnpack");
                    await WriteAllAsync(day.PackPath, pack).ConfigureAwait(false);
                    day.PackLength = pack.Length;
                    day.PackBlocks = blocks;
                }

                foreach(int level in levels)
                {
                    long started = Stopwatch.GetTimestamp();
                    int length = FastBlock.FromDbn(dbn, level).Length;
                    blockTicks.AddOrUpdate(level, Stopwatch.GetTimestamp() - started, (_, v) => v + Stopwatch.GetTimestamp() - started);
                    blockBytes.AddOrUpdate(level, length, (_, v) => v + length);
                    blockDisk.AddOrUpdate(level, OnDisk(length), (_, v) => v + OnDisk(length));
                    started = Stopwatch.GetTimestamp();
                    int zst = Zstd(dbn, level).Length;
                    zstTicks.AddOrUpdate(level, Stopwatch.GetTimestamp() - started, (_, v) => v + Stopwatch.GetTimestamp() - started);
                    zstBytes.AddOrUpdate(level, zst, (_, v) => v + zst);
                    zstDisk.AddOrUpdate(level, OnDisk(zst), (_, v) => v + OnDisk(zst));
                }
            }).ConfigureAwait(false);
            encoding.Stop();
            Console.WriteLine(Invariant($"Written in {encoding.Elapsed.TotalSeconds:N0} s; {mismatches} days differ from their DBN; {notIdentical} fast blocks differ from today's"));

            StringBuilder report = new();
            report.AppendLine(Invariant($"# Day files as DbnBlocks: OPRA.PILLAR {schema}")).AppendLine();
            report.AppendLine(Invariant($"{days.Count:N0} symbol-days of real data ({all.Count:N0} restored), {days.Min(day => day.Date):yyyy-MM-dd} to {days.Max(day => day.Date):yyyy-MM-dd}, each written again from its `.dbn.zst` day file as a `.dbnblock` file, one block of the day at zstd level 3{(sliced ? Invariant($", and as a one-day DbnPack in the proposed `DBNPK02` layout (#83): the header's block, a block per {sliceMinutes}-minute slice of `ts_recv` with records, a 10-byte index entry a block and the trailer") : string.Empty)}. Every form decodes back to the day file's exact DBN: {mismatches} differ. The prototype codec gives byte for byte the blocks today's does: {notIdentical} differ. Written in {encoding.Elapsed.TotalSeconds:N0} s with every level below.")).AppendLine();

            // sizes
            long dbnTotal = days.Sum(day => day.DbnLength);
            long zstTotal = days.Sum(day => day.ZstLength);
            long zstOnDisk = days.Sum(day => OnDisk(day.ZstLength));
            report.AppendLine("## Sizes").AppendLine();
            report.AppendLine(Invariant($"{dbnTotal / 1e6:N1} MB of DBN, {dbnTotal / (double)days.Count / 1e3:N1} KB and {days.Average(day => day.RecordCount):N0} records a symbol-day on average. On disk is each file rounded up to whole 4,096-byte clusters.")).AppendLine();
            report.AppendLine("| Day file | Bytes | Of `.dbn.zst` | On disk | Of `.dbn.zst` on disk | Bytes a day |");
            report.AppendLine("|---|--:|--:|--:|--:|--:|");
            report.AppendLine(Invariant($"| `.dbn.zst`, as the cache writes it | {zstTotal / 1e6:N1} MB | 100.0 % | {zstOnDisk / 1e6:N1} MB | 100.0 % | {zstTotal / (double)days.Count:N0} |"));
            long sizedTotal = days.Sum(day => day.SizedLength);
            report.AppendLine(Invariant($"| `.dbn.zst` of one frame that states its size, level 3 | {sizedTotal / 1e6:N1} MB | {sizedTotal / (double)zstTotal:P1} | {days.Sum(day => OnDisk(day.SizedLength)) / 1e6:N1} MB | {days.Sum(day => OnDisk(day.SizedLength)) / (double)zstOnDisk:P1} | {sizedTotal / (double)days.Count:N0} |"));
            long blockTotal = days.Sum(day => day.BlockLength);
            report.AppendLine(Invariant($"| `.dbnblock`, level 3 | {blockTotal / 1e6:N1} MB | {blockTotal / (double)zstTotal:P1} | {days.Sum(day => OnDisk(day.BlockLength)) / 1e6:N1} MB | {days.Sum(day => OnDisk(day.BlockLength)) / (double)zstOnDisk:P1} | {blockTotal / (double)days.Count:N0} |"));
            if(sliced)
            {
                long packTotal = days.Sum(day => day.PackLength);
                report.AppendLine(Invariant($"| one-day pack, {sliceMinutes}-minute slices ({days.Average(day => day.PackBlocks):N1} blocks a day), level 3 | {packTotal / 1e6:N1} MB | {packTotal / (double)zstTotal:P1} | {days.Sum(day => OnDisk(day.PackLength)) / 1e6:N1} MB | {days.Sum(day => OnDisk(day.PackLength)) / (double)zstOnDisk:P1} | {packTotal / (double)days.Count:N0} |"));
            }

            report.AppendLine().AppendLine("### By zstd level").AppendLine();
            report.AppendLine("The same days at other levels: plain zstd of the DBN, what a `.dbn.zst` day file at that level would hold (Databento's tools read it at any level), and a DbnBlock. Encode is the CPU time of compressing every day once, summed over threads.").AppendLine();
            report.AppendLine("| Level | `.dbn.zst` bytes | Of today's `.dbn.zst` | On disk | Encode | `.dbnblock` bytes | Of today's `.dbn.zst` | On disk | Encode |");
            report.AppendLine("|--:|--:|--:|--:|--:|--:|--:|--:|--:|");
            foreach(int level in levels)
            {
                report.AppendLine(Invariant($"| {level} | {zstBytes[level] / 1e6:N1} MB | {zstBytes[level] / (double)zstTotal:P1} | {zstDisk[level] / (double)zstOnDisk:P1} | {Stopwatch.GetElapsedTime(0, zstTicks[level]).TotalSeconds:N0} s | {blockBytes[level] / 1e6:N1} MB | {blockBytes[level] / (double)zstTotal:P1} | {blockDisk[level] / (double)zstOnDisk:P1} | {Stopwatch.GetElapsedTime(0, blockTicks[level]).TotalSeconds:N0} s |"));
            }

            // reads
            Day[] sample = Enumerable.Range(0, reads).Select(_ => days[random.Next(days.Count)]).ToArray();
            (long Lo, long Hi)[] hours = sample.Select(day => Range(day.Date.AddHours(15), TimeSpan.FromHours(1))).ToArray();
            (long Lo, long Hi)[] quarters = sample.Select(day => Range(day.Date.AddMinutes(13 * 60 + 30 + random.Next(375)), TimeSpan.FromMinutes(15))).ToArray();

            long readMismatches = 0;
            int checkedDays = Math.Min(sample.Length, 300);
            for(int i = 0; i < checkedDays; ++i)
            {
                Day day = sample[i];
                IRecord[] expected = await DayFile.ReadAsync(day.Path, format, CancellationToken.None).ConfigureAwait(false);
                List<(IRecord[] Read, IRecord[] Expected)> pairs = new()
                {
                    (await ReadZstWholeAsync(day, schema).ConfigureAwait(false), expected),
                    (await ReadBlockAsync(day, schema, fast: false, null).ConfigureAwait(false), expected),
                    (await ReadBlockAsync(day, schema, fast: true, null).ConfigureAwait(false), expected),
                    (await ReadBlockAsync(day, schema, fast: true, hours[i]).ConfigureAwait(false), InRange(expected, hours[i])),
                    (await ReadBlockAsync(day, schema, fast: true, quarters[i]).ConfigureAwait(false), InRange(expected, quarters[i])),
                    (await ReadZstStreamedAsync(day, format, quarters[i]).ConfigureAwait(false), InRange(expected, quarters[i])),
                    (await ReadZstWholeAsync(day, schema, fastParse: true).ConfigureAwait(false), expected),
                    (await ParseAsync(schema, Unwrap(ReadFile(day.SizedPath))).ConfigureAwait(false), expected),
                    (await ReadBlockAsync(day, schema, fast: true, null, fastParse: true).ConfigureAwait(false), expected),
                    (await ReadBlockAsync(day, schema, fast: true, quarters[i], fastParse: true).ConfigureAwait(false), InRange(expected, quarters[i])),
                };
                if(sliced)
                {
                    foreach(bool fast in new[] { false, true })
                    {
                        foreach(bool parallel in new[] { false, true })
                        {
                            pairs.Add((await ReadPackAsync(day, schema, fast, parallel, null).ConfigureAwait(false), expected));
                            pairs.Add((await ReadPackAsync(day, schema, fast, parallel, hours[i]).ConfigureAwait(false), InRange(expected, hours[i])));
                            pairs.Add((await ReadPackAsync(day, schema, fast, parallel, quarters[i]).ConfigureAwait(false), InRange(expected, quarters[i])));
                        }
                    }

                    pairs.Add((await ReadPackAsync(day, schema, fast: true, parallel: true, null, fastParse: true).ConfigureAwait(false), expected));
                    pairs.Add((await ReadPackAsync(day, schema, fast: true, parallel: true, quarters[i], fastParse: true).ConfigureAwait(false), InRange(expected, quarters[i])));
                }

                if(pairs.Any(pair => !Same(pair.Read, pair.Expected)))
                {
                    ++readMismatches;
                }
            }

            // the check must see a single changed value
            Day control = sample.First(day => day.RecordCount > 0);
            CbboRecordDbn[] changed = FastParse.Cbbo(Decompress(ReadFile(control.Path)));
            changed[changed.Length / 2].BidSize += 1;
            if(Same(changed, await DayFile.ReadAsync(control.Path, format, CancellationToken.None).ConfigureAwait(false)))
            {
                throw new InvalidOperationException("The read check misses a changed bid size.");
            }

            Console.WriteLine(Invariant($"{readMismatches} of {checkedDays} days read differently"));

            List<(string Name, Func<int, Task<IRecord[]>> Read)> dayRows = new()
            {
                ("`.dbn.zst`, as the cache reads it today", i => DayFile.ReadAsync(sample[i].Path, format, CancellationToken.None).ContinueWith(t => (IRecord[])t.Result, TaskScheduler.Default)),
                ("`.dbn.zst`, read in one go, then decompressed", i => ReadZstWholeAsync(sample[i], schema)),
                ("`.dbnblock`, today's codec", i => ReadBlockAsync(sample[i], schema, fast: false, null)),
                ("`.dbnblock`, prototype codec", i => ReadBlockAsync(sample[i], schema, fast: true, null)),
            };
            if(sliced)
            {
                dayRows.Add(("one-day pack, today's codec, slices in parallel", i => ReadPackAsync(sample[i], schema, fast: false, parallel: true, null)));
                dayRows.Add(("one-day pack, prototype codec, one thread", i => ReadPackAsync(sample[i], schema, fast: true, parallel: false, null)));
                dayRows.Add(("one-day pack, prototype codec, slices in parallel", i => ReadPackAsync(sample[i], schema, fast: true, parallel: true, null)));
            }

            dayRows.Insert(2, ("`.dbn.zst` of one frame that states its size, decompressed into a buffer of that size", i => ParseAsync(schema, Unwrap(ReadFile(sample[i].SizedPath)))));
            dayRows.Add(("prototype parser: `.dbn.zst`, read in one go, then decompressed", i => ReadZstWholeAsync(sample[i], schema, fastParse: true)));
            dayRows.Add(("prototype parser: `.dbn.zst` of one frame that states its size", i => ParseAsync(schema, Unwrap(ReadFile(sample[i].SizedPath)), fastParse: true)));
            dayRows.Add(("prototype parser: `.dbnblock`, prototype codec", i => ReadBlockAsync(sample[i], schema, fast: true, null, fastParse: true)));
            if(sliced)
            {
                dayRows.Add(("prototype parser: one-day pack, prototype codec, one thread", i => ReadPackAsync(sample[i], schema, fast: true, parallel: false, null, fastParse: true)));
                dayRows.Add(("prototype parser: one-day pack, prototype codec, slices in parallel", i => ReadPackAsync(sample[i], schema, fast: true, parallel: true, null, fastParse: true)));
            }

            report.AppendLine().AppendLine("## Whole-day reads").AppendLine();
            report.AppendLine(Invariant($"{reads:N0} random symbol-days a pass, the same in every row, timed on a second pass after an untimed one, so from a warm file cache. A read opens the day's file, reads it, decodes it, parses its records into the client's record objects and closes it. {readMismatches} of {checkedDays:N0} days checked read differently in any row of this section or the next.")).AppendLine();
            report.AppendLine("| Read | Readers | Mean | p50 | p99 | Reads/s |");
            report.AppendLine("|---|--:|--:|--:|--:|--:|");
            foreach(int readers in new[] { 1, 8 })
            {
                foreach((string name, Func<int, Task<IRecord[]>> read) in dayRows)
                {
                    report.AppendLine(await TimeAsync(name, readers, sample.Length, read).ConfigureAwait(false));
                }
            }

            foreach((string title, string text, (long Lo, long Hi)[] ranges) in new[]
            {
                ("One-hour reads", "15:00 to 16:00 UTC of each day", hours),
                ("15-minute reads", "15 minutes of each day from a random minute between 13:30 and 19:45 UTC", quarters),
            })
            {
                List<(string Name, Func<int, Task<IRecord[]>> Read)> rows = new()
                {
                    ("`.dbn.zst`, as the cache reads it today: the day, then filtered", async i => InRange(await DayFile.ReadAsync(sample[i].Path, format, CancellationToken.None).ConfigureAwait(false), ranges[i])),
                    ("`.dbn.zst`, streamed and stopped past the range", i => ReadZstStreamedAsync(sample[i], format, ranges[i])),
                    ("`.dbnblock`, today's codec, the range's records parsed", i => ReadBlockAsync(sample[i], schema, fast: false, ranges[i])),
                    ("`.dbnblock`, prototype codec, the range's records parsed", i => ReadBlockAsync(sample[i], schema, fast: true, ranges[i])),
                };
                if(sliced)
                {
                    rows.Add(("one-day pack, today's codec, the range's slices", i => ReadPackAsync(sample[i], schema, fast: false, parallel: false, ranges[i])));
                    rows.Add(("one-day pack, prototype codec, the range's slices", i => ReadPackAsync(sample[i], schema, fast: true, parallel: false, ranges[i])));
                    rows.Add(("one-day pack, prototype codec, the range's slices in parallel", i => ReadPackAsync(sample[i], schema, fast: true, parallel: true, ranges[i])));
                }

                rows.Add(("prototype parser: `.dbn.zst` of one frame that states its size, the range's records parsed", i => ParseAsync(schema, Window(Unwrap(ReadFile(sample[i].SizedPath)), ranges[i]), fastParse: true)));
                rows.Add(("prototype parser: `.dbnblock`, prototype codec, the range's records parsed", i => ReadBlockAsync(sample[i], schema, fast: true, ranges[i], fastParse: true)));
                if(sliced)
                {
                    rows.Add(("prototype parser: one-day pack, prototype codec, the range's slices", i => ReadPackAsync(sample[i], schema, fast: true, parallel: false, ranges[i], fastParse: true)));
                }

                report.AppendLine().AppendLine(Invariant($"## {title}")).AppendLine();
                report.AppendLine(Invariant($"The same days, each asked for {text}: the records whose `ts_recv` is in the range. From a `.dbnblock`, the whole day is decoded and only the range's records parsed; from a one-day pack, only the slices the range covers are decoded.")).AppendLine();
                report.AppendLine("| Read | Readers | Mean | p50 | p99 | Reads/s |");
                report.AppendLine("|---|--:|--:|--:|--:|--:|");
                foreach(int readers in new[] { 1, 8 })
                {
                    foreach((string name, Func<int, Task<IRecord[]>> read) in rows)
                    {
                        report.AppendLine(await TimeAsync(name, readers, sample.Length, read).ConfigureAwait(false));
                    }
                }
            }

            // where a whole-day read's time goes
            report.AppendLine().AppendLine("## Where a whole-day read's time goes, one reader").AppendLine();
            report.AppendLine("Each step timed on its own over the same days, from bytes already in memory except the first.").AppendLine();
            report.AppendLine("| Step | Mean |");
            report.AppendLine("|---|--:|");
            int steps = Math.Min(sample.Length, 1000);
            byte[][] zstFiles = sample.Take(steps).Select(day => File.ReadAllBytes(day.Path)).ToArray();
            byte[][] blockFiles = sample.Take(steps).Select(day => File.ReadAllBytes(day.BlockPath)).ToArray();
            byte[][] sizedFiles = sample.Take(steps).Select(day => File.ReadAllBytes(day.SizedPath)).ToArray();
            byte[][] dbns = blockFiles.Select(block => DbnBlock.ToDbn(block)).ToArray();
            byte[][] arranged = blockFiles.Select(block => Decompress(block.AsSpan(1).ToArray())).ToArray();
            (string, Action<int>)[] stepRows =
            {
                ("open and read a `.dbnblock` file", i => ReadFile(sample[i].BlockPath)),
                ("open and read a `.dbn.zst` file", i => ReadFile(sample[i].Path)),
                ("decompress a `.dbn.zst`, as a stream (today)", i => Decompress(zstFiles[i])),
                ("decompress a `.dbn.zst` of one frame that states its size, into a buffer of that size", i => Unwrap(sizedFiles[i])),
                ("decompress a block, as a stream (today's codec)", i => Decompress(blockFiles[i].AsSpan(1).ToArray())),
                ("decompress a block into a buffer of its declared size (prototype)", i => System.Buffers.ArrayPool<byte>.Shared.Return(FastBlock.Decompress(blockFiles[i].AsSpan(1), out _))),
                ("unshuffle and undo the delta, today's codec", i => UnshuffleToday(arranged[i])),
                ("unshuffle and undo the delta, prototype", i => UnshuffleFast(arranged[i])),
                ("whole block decode, today's codec", i => DbnBlock.ToDbn(blockFiles[i])),
                ("whole block decode, prototype", i => FastBlock.ToDbn(blockFiles[i])),
                ("parse the DBN into record objects, the client's parser", i => ParseAsync(schema, dbns[i]).GetAwaiter().GetResult()),
                ("parse the DBN into record objects, prototype parser", i => FastParse.Cbbo(dbns[i])),
            };
            foreach((string name, Action<int> step) in stepRows)
            {
                // warmed up long enough for the JIT to have optimized its loops
                for(int pass = 0; pass < 3; ++pass)
                {
                    for(int i = 0; i < steps; ++i)
                    {
                        step(i);
                    }
                }

                // each day's step run once more just before it is timed, so its bytes are in the CPU's cache, as a read's just-decoded bytes are
                long ticks = 0;
                for(int i = 0; i < steps; ++i)
                {
                    step(i);
                    long started = Stopwatch.GetTimestamp();
                    step(i);
                    ticks += Stopwatch.GetTimestamp() - started;
                }

                string line = Invariant($"| {name} | {Stopwatch.GetElapsedTime(0, ticks).TotalMilliseconds / steps:N3} ms |");
                Console.WriteLine(line);
                report.AppendLine(line);
            }


            await WriteSectionAsync(report, settings, format, sample, sliced ? sliceMinutes : 0, Math.Min(writeDays, sample.Length), folder).ConfigureAwait(false);
            await CompactionSectionAsync(report, format, days, sliced, compactDays, folder).ConfigureAwait(false);

            Directory.CreateDirectory(settings.ResultsFolder);
            string reportPath = Path.Combine(settings.ResultsFolder, "dayblock-probe.md");
            File.WriteAllText(reportPath, report.ToString());
            Console.WriteLine(report.ToString());
            Console.WriteLine(Invariant($"Written to {reportPath}"));
        }

        /// <summary>
        /// Times the save of a downloaded day: the records encoded and written to a temporary file, flushed to disk and renamed into place
        /// </summary>
        private static async Task WriteSectionAsync(StringBuilder report, BenchmarkSettings settings, DayFileFormat<ICbboRecord, CbboRecordDbn> format, Day[] sample, int sliceMinutes, int count, string folder)
        {
            Day[] days = sample.Distinct().Take(count).ToArray();
            CbboRecordDbn[][] records = new CbboRecordDbn[days.Length][];
            for(int i = 0; i < days.Length; ++i)
            {
                records[i] = await DayFile.ReadAsync(days[i].Path, format, CancellationToken.None).ConfigureAwait(false);
            }

            string writes = Path.Combine(folder, "writes");
            Directory.CreateDirectory(writes);
            List<(string Name, Func<int, Task> Write)> rows = new()
            {
                ("`.dbn.zst`, as the cache saves it today", i => DayFile.WriteAsync(Path.Combine(writes, Invariant($"{i}.dbn.zst")), format, days[i].Dataset, days[i].Symbol, days[i].Date, records[i], overwrite: true, CancellationToken.None)),
                ("`.dbnblock`, today's codec", async i => await SaveAsync(Path.Combine(writes, Invariant($"{i}.dbnblock")), DbnBlock.FromDbn(await DayFile.EncodeDbnAsync(format, days[i].Dataset, days[i].Symbol, days[i].Date, records[i], CancellationToken.None).ConfigureAwait(false))).ConfigureAwait(false)),
                ("`.dbnblock`, prototype codec", async i => await SaveAsync(Path.Combine(writes, Invariant($"{i}.dbnblock")), FastBlock.FromDbn(await DayFile.EncodeDbnAsync(format, days[i].Dataset, days[i].Symbol, days[i].Date, records[i], CancellationToken.None).ConfigureAwait(false))).ConfigureAwait(false)),
            };
            if(sliceMinutes > 0)
            {
                rows.Add(("one-day pack, prototype codec", async i => await SaveAsync(Path.Combine(writes, Invariant($"{i}.dbnpack")), EncodePack(await DayFile.EncodeDbnAsync(format, days[i].Dataset, days[i].Symbol, days[i].Date, records[i], CancellationToken.None).ConfigureAwait(false), days[i].Date, sliceMinutes, out _)).ConfigureAwait(false)));
            }

            List<(string Name, Func<int, Task> Encode)> encodes = new()
            {
                ("`.dbn.zst`", i => DayFile.MeasureAsync(format, days[i].Dataset, days[i].Symbol, days[i].Date, records[i], CancellationToken.None)),
                ("`.dbnblock`, today's codec", async i => DbnBlock.FromDbn(await DayFile.EncodeDbnAsync(format, days[i].Dataset, days[i].Symbol, days[i].Date, records[i], CancellationToken.None).ConfigureAwait(false))),
                ("`.dbnblock`, prototype codec", async i => FastBlock.FromDbn(await DayFile.EncodeDbnAsync(format, days[i].Dataset, days[i].Symbol, days[i].Date, records[i], CancellationToken.None).ConfigureAwait(false))),
            };
            if(sliceMinutes > 0)
            {
                encodes.Add(("one-day pack, prototype codec", async i => EncodePack(await DayFile.EncodeDbnAsync(format, days[i].Dataset, days[i].Symbol, days[i].Date, records[i], CancellationToken.None).ConfigureAwait(false), days[i].Date, sliceMinutes, out _)));
            }

            report.AppendLine().AppendLine("## Saving a downloaded day").AppendLine();
            report.AppendLine(Invariant($"{days.Length:N0} of the days, their records parsed beforehand as a download gives them. A save encodes the records, writes them to a temporary file, flushes it to disk and renames it into place, as `DayFile.WriteAsync` does; encode alone is the same without the file.")).AppendLine();
            report.AppendLine("| Save | Writers | Mean | p50 | p99 | Saves/s |");
            report.AppendLine("|---|--:|--:|--:|--:|--:|");
            foreach(int writers in new[] { 1, 8 })
            {
                foreach((string name, Func<int, Task> write) in rows)
                {
                    report.AppendLine(await TimeAsync(name, writers, days.Length, async i => { await write(i).ConfigureAwait(false); return null; }).ConfigureAwait(false));
                }
            }

            foreach((string name, Func<int, Task> encode) in encodes)
            {
                report.AppendLine(await TimeAsync("encode alone: " + name, 1, days.Length, async i => { await encode(i).ConfigureAwait(false); return null; }).ConfigureAwait(false));
            }
        }

        /// <summary>
        /// Builds month packs from the busiest month's days, by re-encoding the day files as compaction does today, and by copying blocks
        /// from block day files, each written and then verified
        /// </summary>
        private static async Task CompactionSectionAsync(StringBuilder report, DayFileFormat<ICbboRecord, CbboRecordDbn> format, List<Day> days, bool sliced, int count, string folder)
        {
            var month = days.GroupBy(day => (day.Date.Year, day.Date.Month)).OrderByDescending(group => group.Count()).First();
            Day[] picked = month.OrderBy(day => day.Symbol, StringComparer.Ordinal).ThenBy(day => day.Date).Take(count).ToArray();
            string packs = Path.Combine(folder, "packs");
            Directory.CreateDirectory(packs);

            report.AppendLine().AppendLine("## Compaction into a month pack").AppendLine();
            report.AppendLine(Invariant($"{picked.Length:N0} symbol-days of {month.Key.Year}-{month.Key.Month:00}, symbol then day, written as month packs in groups of the days split by symbol, each group written by one thread and then verified, as a compaction does. A simulation of the compactor's work on its blocks, not the compactor itself: no listing, no index of the cache, no publishing.")).AppendLine();
            report.AppendLine("- **Re-encode (today):** read each `.dbn.zst` day file into records, encode them to DBN, encode the block, append it; verify by reading each block back, decoding and parsing it, and checking it record for record against the day file read again.");
            report.AppendLine("- **Copy:** read each block day file and append its bytes; verify by reading each block back and checking it byte for byte against the day file read again.");
            report.AppendLine("- **Copy, decode-checked:** as copy, but verify by decoding and parsing each block read back, its record count checked, as a pack reader checks it.").AppendLine();
            report.AppendLine("| Build | Groups | Write | Verify | Total | Symbol-days/s |");
            report.AppendLine("|---|--:|--:|--:|--:|--:|");
            List<(string Name, Func<Day, byte[]> Copy)> copies = new() { ("`.dbnblock` files", day => ReadFile(day.BlockPath)) };
            foreach(int groups in new[] { 1, 8 })
            {
                Day[][] split = picked.GroupBy(day => (int)((uint)day.Symbol.GetHashCode(StringComparison.Ordinal) % groups)).Select(group => group.ToArray()).ToArray();
                report.AppendLine(await CompactAsync("re-encode `.dbn.zst` day files (today)", groups, split, packs, async (day, stream) =>
                {
                    CbboRecordDbn[] records = await DayFile.ReadAsync(day.Path, format, CancellationToken.None).ConfigureAwait(false);
                    byte[] block = DbnBlock.FromDbn(await DayFile.EncodeDbnAsync(format, day.Dataset, day.Symbol, day.Date, records, CancellationToken.None).ConfigureAwait(false));
                    stream.Write(block);
                    return (block.Length, records.Length);
                }, async (day, block, recordCount) =>
                {
                    IRecord[] read = await ParseAsync(day.Schema, DbnBlock.ToDbn(block)).ConfigureAwait(false);
                    CbboRecordDbn[] expected = await DayFile.ReadAsync(day.Path, format, CancellationToken.None).ConfigureAwait(false);
                    return read.Length == expected.Length && Enumerable.Range(0, read.Length).All(i => format.RecordSchema.FindDifferentColumn(expected[i], (CbboRecordDbn)read[i]) == null);
                }).ConfigureAwait(false));
                report.AppendLine(await CompactAsync("copy `.dbnblock` blocks", groups, split, packs, (day, stream) =>
                {
                    byte[] block = ReadFile(day.BlockPath);
                    stream.Write(block);
                    return Task.FromResult((block.Length, day.RecordCount));
                }, (day, block, recordCount) => Task.FromResult(block.AsSpan().SequenceEqual(ReadFile(day.BlockPath)))).ConfigureAwait(false));
                report.AppendLine(await CompactAsync("copy `.dbnblock` blocks, decode-checked", groups, split, packs, (day, stream) =>
                {
                    byte[] block = ReadFile(day.BlockPath);
                    stream.Write(block);
                    return Task.FromResult((block.Length, day.RecordCount));
                }, async (day, block, recordCount) => (await ParseAsync(day.Schema, FastBlock.ToDbn(block)).ConfigureAwait(false)).Length == recordCount).ConfigureAwait(false));
                if(sliced)
                {
                    report.AppendLine(await CompactAsync("copy one-day packs' blocks", groups, split, packs, (day, stream) =>
                    {
                        byte[] blocks = PackBlocks(ReadFile(day.PackPath));
                        stream.Write(blocks);
                        return Task.FromResult((blocks.Length, day.RecordCount));
                    }, (day, block, recordCount) => Task.FromResult(block.AsSpan().SequenceEqual(PackBlocks(ReadFile(day.PackPath))))).ConfigureAwait(false));
                }
            }
        }

        private static async Task<string> CompactAsync(string name, int groups, Day[][] split, string packs, Func<Day, FileStream, Task<(int Length, int Records)>> write, Func<Day, byte[], int, Task<bool>> verify)
        {
            long failures = 0;
            TimeSpan writing = TimeSpan.Zero;
            TimeSpan verifying = TimeSpan.Zero;
            foreach(bool timed in new[] { false, true })
            {
                long[] writeTicks = new long[split.Length];
                long[] verifyTicks = new long[split.Length];
                Stopwatch wall = Stopwatch.StartNew();
                await Parallel.ForEachAsync(Enumerable.Range(0, split.Length), new ParallelOptions { MaxDegreeOfParallelism = groups }, async (g, _) =>
                {
                    string path = Path.Combine(packs, Invariant($"group{g}.pack"));
                    List<(Day Day, long Offset, int Length, int Records)> index = new();
                    long started = Stopwatch.GetTimestamp();
                    using(FileStream stream = new(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
                    {
                        stream.Write(PackMagic);
                        foreach(Day day in split[g])
                        {
                            long offset = stream.Position;
                            (int length, int records) = await write(day, stream).ConfigureAwait(false);
                            index.Add((day, offset, length, records));
                        }

                        stream.Flush(flushToDisk: true);
                    }

                    writeTicks[g] = Stopwatch.GetTimestamp() - started;
                    started = Stopwatch.GetTimestamp();
                    using(SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        foreach((Day day, long offset, int length, int records) in index)
                        {
                            byte[] block = new byte[length];
                            RandomAccess.Read(handle, block, offset);
                            if(!await verify(day, block, records).ConfigureAwait(false))
                            {
                                Interlocked.Increment(ref failures);
                            }
                        }
                    }

                    verifyTicks[g] = Stopwatch.GetTimestamp() - started;
                }).ConfigureAwait(false);
                wall.Stop();
                if(timed)
                {
                    // the groups run side by side: each phase takes as long as its slowest group
                    writing = Stopwatch.GetElapsedTime(0, writeTicks.Max());
                    verifying = Stopwatch.GetElapsedTime(0, verifyTicks.Max());
                    string line = Invariant($"| {name}{(failures > 0 ? Invariant($" ({failures} failed)") : string.Empty)} | {groups} | {writing.TotalSeconds:N2} s | {verifying.TotalSeconds:N2} s | {wall.Elapsed.TotalSeconds:N2} s | {split.Sum(group => group.Length) / wall.Elapsed.TotalSeconds:N0} |");
                    Console.WriteLine(line);
                    return line;
                }

                failures = 0;
            }

            return null;
        }

        // ---- the one-day pack: magic, the header's block, a block per slice with records, an index, a trailer

        /// <summary>
        /// Encodes a day as a one-day pack: its DBN header as a block, then a block of each slice's records, then the index of 10-byte
        /// entries (day and slice in 2 bytes, length, record count) and the trailer, as #83 proposes
        /// </summary>
        public static byte[] EncodePack(byte[] dbn, DateTime date, int minutes, out int blockCount)
        {
            int start = 8 + (int)BinaryPrimitives.ReadUInt32LittleEndian(dbn.AsSpan(4));
            int size = dbn.Length > start ? dbn[start] * 4 : 0;
            int count = size == 0 ? 0 : (dbn.Length - start) / size;
            List<(int Slice, byte[] Bytes, int Records)> blocks = new() { (HeaderSlice, FastBlock.FromDbn(dbn.AsSpan(0, start)), 0) };
            long dayStart = (date - DateTime.UnixEpoch).Ticks * 100;
            long sliceNs = minutes * 60_000_000_000L;
            int last = (1440 / minutes) - 1;
            int current = -1;
            int first = 0;
            for(int i = 0; i <= count; ++i)
            {
                int slice = i == count ? int.MaxValue : Math.Clamp((int)Math.Max(0, (TsRecv(dbn, start, size, i) - dayStart) / sliceNs), 0, last);
                if(i == count || slice > current)
                {
                    if(i > first)
                    {
                        byte[] piece = new byte[EmptyPrelude.Length + ((i - first) * size)];
                        EmptyPrelude.CopyTo(piece, 0);
                        dbn.AsSpan(start + (first * size), (i - first) * size).CopyTo(piece.AsSpan(EmptyPrelude.Length));
                        blocks.Add((current, FastBlock.FromDbn(piece), i - first));
                    }

                    current = slice;
                    first = i;
                }
            }

            blockCount = blocks.Count;
            using MemoryStream pack = new();
            pack.Write(PackMagic);
            foreach((int _, byte[] bytes, int _) in blocks)
            {
                pack.Write(bytes);
            }

            long indexOffset = pack.Position;
            Span<byte> entry = stackalloc byte[10];
            BinaryPrimitives.WriteUInt16LittleEndian(entry, (ushort)minutes);
            pack.Write(entry[..2]);
            BinaryPrimitives.WriteInt32LittleEndian(entry, blocks.Count);
            pack.Write(entry[..4]);
            foreach((int slice, byte[] bytes, int records) in blocks)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(entry, (ushort)((date.Day << 7) | slice));
                BinaryPrimitives.WriteUInt32LittleEndian(entry[2..], (uint)bytes.Length);
                BinaryPrimitives.WriteUInt32LittleEndian(entry[6..], (uint)records);
                pack.Write(entry);
            }

            int indexLength = (int)(pack.Position - indexOffset);
            Span<byte> trailer = stackalloc byte[12];
            BinaryPrimitives.WriteInt64LittleEndian(trailer, indexOffset);
            BinaryPrimitives.WriteInt32LittleEndian(trailer[8..], indexLength);
            pack.Write(trailer);
            pack.Write(PackMagic);
            return pack.ToArray();
        }

        /// <summary>
        /// Reads a one-day pack's index: each block's slice, place and record count, its places added up from the lengths
        /// </summary>
        private static (int Slice, int Offset, int Length, int Records)[] ReadIndex(ReadOnlySpan<byte> pack)
        {
            int trailer = pack.Length - 19;
            if(!pack[^7..].SequenceEqual(PackMagic) || !pack[..7].SequenceEqual(PackMagic))
            {
                throw new InvalidDataException("No one-day pack.");
            }

            int indexOffset = (int)BinaryPrimitives.ReadInt64LittleEndian(pack[trailer..]);
            ReadOnlySpan<byte> index = pack[indexOffset..trailer];
            int entries = BinaryPrimitives.ReadInt32LittleEndian(index[2..]);
            (int, int, int, int)[] blocks = new (int, int, int, int)[entries];
            int offset = PackMagic.Length;
            for(int i = 0; i < entries; ++i)
            {
                ReadOnlySpan<byte> entry = index.Slice(6 + (i * 10), 10);
                int length = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry[2..]);
                blocks[i] = (BinaryPrimitives.ReadUInt16LittleEndian(entry) & 0x7f, offset, length, (int)BinaryPrimitives.ReadUInt32LittleEndian(entry[6..]));
                offset += length;
            }

            return blocks;
        }

        private static byte[] PackBlocks(byte[] pack)
        {
            int indexOffset = (int)BinaryPrimitives.ReadInt64LittleEndian(pack.AsSpan(pack.Length - 19));
            return pack.AsSpan(PackMagic.Length, indexOffset - PackMagic.Length).ToArray();
        }

        private static byte[] DecodePack(byte[] pack, out byte[] header)
        {
            var index = ReadIndex(pack);
            header = DbnBlock.ToDbn(pack.AsSpan(index[0].Offset, index[0].Length));
            using MemoryStream dbn = new();
            dbn.Write(header);
            foreach(var entry in index.Skip(1))
            {
                dbn.Write(DbnBlock.ToDbn(pack.AsSpan(entry.Offset, entry.Length)).AsSpan(EmptyPrelude.Length));
            }

            return dbn.ToArray();
        }

        // ---- reads

        private static async Task<IRecord[]> ReadPackAsync(Day day, string schema, bool fast, bool parallel, (long Lo, long Hi)? range, bool fastParse = false)
        {
            byte[] pack = ReadFile(day.PackPath);
            var index = ReadIndex(pack);
            byte[] header = fast ? FastBlock.ToDbn(pack.AsSpan(index[0].Offset, index[0].Length)) : DbnBlock.ToDbn(pack.AsSpan(index[0].Offset, index[0].Length));
            int minutes = BinaryPrimitives.ReadUInt16LittleEndian(pack.AsSpan((int)BinaryPrimitives.ReadInt64LittleEndian(pack.AsSpan(pack.Length - 19))));
            var wanted = index.Skip(1).ToArray();
            if(range != null)
            {
                long dayStart = (day.Date - DateTime.UnixEpoch).Ticks * 100;
                long sliceNs = minutes * 60_000_000_000L;
                int firstSlice = (int)Math.Max(0, (range.Value.Lo - dayStart) / sliceNs);
                int lastSlice = (int)((range.Value.Hi - 1 - dayStart) / sliceNs);
                wanted = wanted.Where(entry => entry.Slice >= firstSlice && entry.Slice <= lastSlice).ToArray();
            }

            if(wanted.Length == 0)
            {
                return Array.Empty<IRecord>();
            }

            Func<(int Slice, int Offset, int Length, int Records), Task<IRecord[]>> one = entry =>
            {
                byte[] dbn = fast
                    ? FastBlock.ToDbnWithHeader(pack.AsSpan(entry.Offset, entry.Length), header)
                    : Join(header, DbnBlock.ToDbn(pack.AsSpan(entry.Offset, entry.Length)));
                return ParseAsync(schema, range == null ? dbn : Window(dbn, range.Value), fastParse);
            };
            IRecord[][] parts;
            if(parallel && wanted.Length > 1)
            {
                parts = await Task.WhenAll(wanted.Select(entry => Task.Run(() => one(entry)))).ConfigureAwait(false);
            }
            else
            {
                parts = new IRecord[wanted.Length][];
                for(int i = 0; i < wanted.Length; ++i)
                {
                    parts[i] = await one(wanted[i]).ConfigureAwait(false);
                }
            }

            return parts.Length == 1 ? parts[0] : parts.SelectMany(part => part).ToArray();
        }

        private static Task<IRecord[]> ReadBlockAsync(Day day, string schema, bool fast, (long Lo, long Hi)? range, bool fastParse = false)
        {
            byte[] block = ReadFile(day.BlockPath);
            byte[] dbn = fast ? FastBlock.ToDbn(block) : DbnBlock.ToDbn(block);
            return ParseAsync(schema, range == null ? dbn : Window(dbn, range.Value), fastParse);
        }

        private static Task<IRecord[]> ReadZstWholeAsync(Day day, string schema, bool fastParse = false)
        {
            return ParseAsync(schema, Decompress(ReadFile(day.Path)), fastParse);
        }

        private static async Task<IRecord[]> ReadZstStreamedAsync(Day day, DayFileFormat<ICbboRecord, CbboRecordDbn> format, (long Lo, long Hi) range)
        {
            DateTime lo = DateTime.UnixEpoch.AddTicks(range.Lo / 100);
            DateTime hi = DateTime.UnixEpoch.AddTicks(range.Hi / 100);
            List<IRecord> records = new();
            await using FileStream file = new(day.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, useAsync: true);
            await using DecompressionStream dbn = new(file, leaveOpen: true);
            await foreach(CbboRecordDbn record in format.ReadDbn(dbn, CancellationToken.None).ConfigureAwait(false))
            {
                if(record.TsReceivedUtc >= hi)
                {
                    break;
                }

                if(record.TsReceivedUtc >= lo)
                {
                    records.Add(record);
                }
            }

            return records.ToArray();
        }

        /// <summary>
        /// A DBN of the header and only the records whose <c>ts_recv</c> is in the range, the records being in <c>ts_recv</c> order
        /// </summary>
        private static byte[] Window(byte[] dbn, (long Lo, long Hi) range)
        {
            int start = 8 + (int)BinaryPrimitives.ReadUInt32LittleEndian(dbn.AsSpan(4));
            int size = dbn.Length > start ? dbn[start] * 4 : 0;
            int count = size == 0 ? 0 : (dbn.Length - start) / size;
            int first = Lower(dbn, start, size, count, range.Lo);
            int last = Lower(dbn, start, size, count, range.Hi);
            byte[] window = new byte[start + ((last - first) * size)];
            dbn.AsSpan(0, start).CopyTo(window);
            dbn.AsSpan(start + (first * size), (last - first) * size).CopyTo(window.AsSpan(start));
            return window;
        }

        private static int Lower(byte[] dbn, int start, int size, int count, long ns)
        {
            int lo = 0;
            int hi = count;
            while(lo < hi)
            {
                int mid = (lo + hi) / 2;
                if(TsRecv(dbn, start, size, mid) < ns)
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

        private static long TsRecv(ReadOnlySpan<byte> dbn, int start, int size, int index)
        {
            return (long)BinaryPrimitives.ReadUInt64LittleEndian(dbn[(start + (index * size) + TsRecvOffset)..]);
        }

        private static IRecord[] InRange(IRecord[] records, (long Lo, long Hi) range)
        {
            DateTime lo = DateTime.UnixEpoch.AddTicks(range.Lo / 100);
            DateTime hi = DateTime.UnixEpoch.AddTicks(range.Hi / 100);
            return records.Where(record => ((ICbboRecord)record).TsReceivedUtc >= lo && ((ICbboRecord)record).TsReceivedUtc < hi).ToArray();
        }

        private static (long Lo, long Hi) Range(DateTime from, TimeSpan length)
        {
            long lo = (from - DateTime.UnixEpoch).Ticks * 100;
            return (lo, lo + (length.Ticks * 100));
        }

        private static async Task<IRecord[]> ParseAsync(string schema, byte[] dbn, bool fastParse = false)
        {
            if(fastParse)
            {
                return FastParse.Cbbo(dbn);
            }

            List<IRecord> records = new();
            using MemoryStream stream = new(dbn, writable: false);
            DayFileFormat<ICbboRecord, CbboRecordDbn> format = schema == "cbbo-1s" ? DayFileFormats.Cbbo1Sec : DayFileFormats.Cbbo1Min;
            await foreach(IRecord record in format.ReadDbn(stream, CancellationToken.None).ConfigureAwait(false))
            {
                records.Add(record);
            }

            return records.ToArray();
        }

        // ---- helpers

        private static async Task<string> TimeAsync(string name, int workers, int count, Func<int, Task<IRecord[]>> work)
        {
            double[] latencies = new double[count];
            Stopwatch wall = new();
            foreach(bool timed in new[] { false, true })
            {
                wall.Restart();
                await Parallel.ForEachAsync(Enumerable.Range(0, count), new ParallelOptions { MaxDegreeOfParallelism = workers }, async (i, _) =>
                {
                    long started = Stopwatch.GetTimestamp();
                    await work(i).ConfigureAwait(false);
                    latencies[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                }).ConfigureAwait(false);
                wall.Stop();
            }

            double[] sorted = latencies.Order().ToArray();
            string line = Invariant($"| {name} | {workers} | {sorted.Average():N3} ms | {sorted[sorted.Length / 2]:N3} ms | {sorted[(int)(sorted.Length * 0.99)]:N3} ms | {count / wall.Elapsed.TotalSeconds:N0} |");
            Console.WriteLine(line);
            return line;
        }

        /// <summary>
        /// Checks the prototype's transpose and codec on invented records of every count from 0 to 40, before anything is measured
        /// </summary>
        private static void Check()
        {
            Random random = new(7);
            for(int count = 0; count <= 40; ++count)
            {
                foreach(int size in new[] { 8, 16, 80 })
                {
                    byte[] dbn = new byte[16 + (count * size)];
                    EmptyPrelude.CopyTo(dbn, 0);
                    BinaryPrimitives.WriteUInt32LittleEndian(dbn.AsSpan(4), 8);
                    random.NextBytes(dbn.AsSpan(8, 8));
                    for(int r = 0; r < count; ++r)
                    {
                        random.NextBytes(dbn.AsSpan(16 + (r * size), size));
                        dbn[16 + (r * size)] = (byte)(size / 4);
                    }

                    byte[] block = DbnBlock.FromDbn(dbn);
                    if(!FastBlock.FromDbn(dbn).AsSpan().SequenceEqual(block) || !FastBlock.ToDbn(block).AsSpan().SequenceEqual(dbn))
                    {
                        throw new InvalidOperationException(Invariant($"The prototype codec differs at {count} records of {size} bytes."));
                    }
                }
            }
        }

        private static byte[] UnshuffleFast(byte[] arranged)
        {
            FastBlock.TryFindRecords(arranged, out int start, out int size, out int count, arranged: true);
            byte[] dbn = GC.AllocateUninitializedArray<byte>(arranged.Length);
            arranged.AsSpan(0, start).CopyTo(dbn);
            FastBlock.Restore(arranged.AsSpan(start), dbn.AsSpan(start), size, count);
            return dbn;
        }

        /// <summary>
        /// Today's unshuffle and delta sum, a copy of <c>DbnBlock</c>'s, byte by byte
        /// </summary>
        private static byte[] UnshuffleToday(byte[] arranged)
        {
            FastBlock.TryFindRecords(arranged, out int start, out int size, out int count, arranged: true);
            byte[] dbn = new byte[arranged.Length];
            arranged.AsSpan(0, start).CopyTo(dbn);
            Span<byte> records = dbn.AsSpan(start);
            for(int r = 0; r < count; ++r)
            {
                Span<byte> record = records.Slice(r * size, size);
                for(int b = 0; b < size; ++b)
                {
                    record[b] = arranged[start + (b * count) + r];
                }

                if(r > 0)
                {
                    ReadOnlySpan<byte> previous = records.Slice((r - 1) * size, size);
                    for(int w = 0; w < size; w += sizeof(ulong))
                    {
                        ulong value = BinaryPrimitives.ReadUInt64LittleEndian(record[w..]) + BinaryPrimitives.ReadUInt64LittleEndian(previous[w..]);
                        BinaryPrimitives.WriteUInt64LittleEndian(record[w..], value);
                    }
                }
            }

            return dbn;
        }

        private static byte[] Join(byte[] header, byte[] slice)
        {
            byte[] dbn = new byte[header.Length + slice.Length - EmptyPrelude.Length];
            header.CopyTo(dbn, 0);
            slice.AsSpan(EmptyPrelude.Length).CopyTo(dbn.AsSpan(header.Length));
            return dbn;
        }

        /// <summary>
        /// Tells whether two reads gave the same records, every property of every record compared
        /// </summary>
        private static bool Same(IRecord[] read, IRecord[] expected)
        {
            if(read.Length != expected.Length)
            {
                return false;
            }

            for(int i = 0; i < read.Length; ++i)
            {
                if(FastParse.Difference((CbboRecordDbn)read[i], (CbboRecordDbn)expected[i]) != null)
                {
                    return false;
                }
            }

            return true;
        }

        private static int RecordCount(byte[] dbn)
        {
            int start = 8 + (int)BinaryPrimitives.ReadUInt32LittleEndian(dbn.AsSpan(4));
            return dbn.Length > start ? (dbn.Length - start) / (dbn[start] * 4) : 0;
        }

        private static long OnDisk(long length)
        {
            return (length + 4095) / 4096 * 4096;
        }

        private static byte[] Zstd(byte[] dbn, int level)
        {
            using MemoryStream target = new();
            using(CompressionStream zstd = new(target, level, leaveOpen: true))
            {
                zstd.Write(dbn);
            }

            return target.ToArray();
        }

        /// <summary>
        /// Compresses DBN into one zstd frame that states its size: standard zstd, as any zstd reader reads it
        /// </summary>
        private static byte[] Sized(byte[] dbn, int level)
        {
            using Compressor compressor = new(level);
            return compressor.Wrap(dbn).ToArray();
        }

        /// <summary>
        /// Decompresses one zstd frame into a buffer of the size it states
        /// </summary>
        private static byte[] Unwrap(byte[] frame)
        {
            ulong size = Decompressor.GetDecompressedSize(frame);
            if(size == 0 || size > int.MaxValue)
            {
                throw new InvalidDataException("A frame states no size.");
            }

            byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent((int)size);
            try
            {
                using Decompressor decompressor = new();
                int length = decompressor.Unwrap(frame, buffer.AsSpan(0, (int)size));
                return buffer.AsSpan(0, length).ToArray();
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private static byte[] Decompress(byte[] compressed)
        {
            using MemoryStream source = new(compressed, writable: false);
            using DecompressionStream zstd = new(source);
            using MemoryStream target = new();
            zstd.CopyTo(target);
            return target.ToArray();
        }

        private static byte[] ReadFile(string path)
        {
            using SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            byte[] bytes = new byte[RandomAccess.GetLength(handle)];
            int read = 0;
            while(read < bytes.Length)
            {
                read += RandomAccess.Read(handle, bytes.AsSpan(read), read);
            }

            return bytes;
        }

        private static async Task WriteAllAsync(string path, byte[] bytes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            await File.WriteAllBytesAsync(path, bytes).ConfigureAwait(false);
        }

        /// <summary>
        /// Saves a file as the cache saves a day file: a temporary file, flushed to disk, renamed into place
        /// </summary>
        private static async Task SaveAsync(string path, byte[] bytes)
        {
            string temporary = Invariant($"{path}.{Guid.NewGuid():N}.tmp");
            await using(FileStream file = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await file.WriteAsync(bytes).ConfigureAwait(false);
                file.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, overwrite: true);
        }

        private static string Twin(string folder, string form, string root, string path, string extension)
        {
            string relative = Path.GetRelativePath(root, path);
            return Path.Combine(folder, form, relative[..^DayFileName.Extension.Length] + extension);
        }

        private static int Env(string name, int fallback)
        {
            return int.TryParse(Environment.GetEnvironmentVariable(name), out int value) ? value : fallback;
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

            public long ZstLength { get; set; }

            public int RecordCount { get; set; }

            public string BlockPath { get; set; }

            public string SizedPath { get; set; }

            public long SizedLength { get; set; }

            public long BlockLength { get; set; }

            public string PackPath { get; set; }

            public long PackLength { get; set; }

            public int PackBlocks { get; set; }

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
