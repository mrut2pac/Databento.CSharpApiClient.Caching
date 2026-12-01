using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Cache;

using ZstdSharp;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// A probe of a trained zstd dictionary for small day blocks (issue #71): a 1-minute symbol-day is a few KB, so zstd has little of
    /// its own to learn from, and a file just over 4 KB takes two clusters. A dictionary is trained on the delta-shuffled records of the
    /// earliest month's days and used on the later months' days, at several sizes and levels, against blocks without one.
    /// </summary>
    internal static class DictProbe
    {
        public static async Task RunAsync(BenchmarkSettings settings, CancellationToken cancellationToken)
        {
            string schema = Environment.GetEnvironmentVariable("PROBE_SCHEMA") ?? "cbbo-1m";
            int maxDays = int.TryParse(Environment.GetEnvironmentVariable("PROBE_DAYS"), out int d) ? d : 40000;
            int train = int.TryParse(Environment.GetEnvironmentVariable("PROBE_TRAIN"), out int t) ? t : 4000;
            int[] dictSizes = (Environment.GetEnvironmentVariable("PROBE_DICT_SIZES") ?? "16384,65536,112640").Split(',').Select(int.Parse).ToArray();
            int[] levels = (Environment.GetEnvironmentVariable("PROBE_LEVELS") ?? "3,9,19").Split(',').Select(int.Parse).ToArray();
            Random random = new(settings.Seed);

            List<(string Path, DateTime Date)> all = Directory.EnumerateFiles(Path.Combine(settings.RestoredRoot, "OPRA.PILLAR", schema), "*" + DayFileName.Extension, SearchOption.AllDirectories)
                .Select(path => (path, ok: DayFileName.TryParse(Path.GetFileName(path), CacheMetadata.UtcCutoff, out _, out DateTime date), date))
                .Where(x => x.ok)
                .Select(x => (x.path, x.date))
                .ToList();
            DateTime firstMonth = all.Min(x => new DateTime(x.Date.Year, x.Date.Month, 1));
            List<(string Path, DateTime Date)> early = all.Where(x => x.Date < firstMonth.AddMonths(1)).OrderBy(_ => random.Next()).Take(train).ToList();
            List<(string Path, DateTime Date)> later = all.Where(x => x.Date >= firstMonth.AddMonths(1)).OrderBy(_ => random.Next()).Take(maxDays).ToList();
            Console.WriteLine(Invariant($"{all.Count:N0} {schema} days; training on {early.Count:N0} of {firstMonth:yyyy-MM}, testing on {later.Count:N0} later"));

            byte[][] trainSet = await ArrangeAllAsync(early.Select(x => x.Path).ToList(), cancellationToken).ConfigureAwait(false);
            byte[][] testSet = await ArrangeAllAsync(later.Select(x => x.Path).ToList(), cancellationToken).ConfigureAwait(false);
            long zst = later.Sum(x => new FileInfo(x.Path).Length);
            long zstDisk = later.Sum(x => OnDisk(new FileInfo(x.Path).Length));
            long dbn = testSet.Sum(x => (long)x.Length);

            StringBuilder report = new();
            report.AppendLine(Invariant($"# A zstd dictionary for day blocks: OPRA.PILLAR {schema}")).AppendLine();
            report.AppendLine(Invariant($"Trained on the delta-shuffled DBN of {early.Count:N0} random symbol-days of {firstMonth:yyyy-MM}, used on {later.Count:N0} random symbol-days of the later months ({dbn / 1e6:N1} MB of DBN, {dbn / (double)later.Count / 1e3:N1} KB a day). A block with a dictionary is the same block encoding, its zstd frame compressed with the dictionary; a reader needs the same dictionary. On disk is each file rounded up to whole 4,096-byte clusters; a file of one cluster or less is counted as one.")).AppendLine();
            report.AppendLine("| Block | Level | Bytes | Of `.dbn.zst` | On disk | Of `.dbn.zst` on disk | Files of one cluster | Train | Decode a day |");
            report.AppendLine("|---|--:|--:|--:|--:|--:|--:|--:|--:|");
            report.AppendLine(Invariant($"| `.dbn.zst` day files | 3 | {zst / 1e6:N1} MB | 100.0 % | {zstDisk / 1e6:N1} MB | 100.0 % | {later.Count(x => new FileInfo(x.Path).Length <= 4096) / (double)later.Count:P1} | | |"));
            foreach(int level in levels)
            {
                report.AppendLine(Line("no dictionary", level, null, testSet, zst, zstDisk, TimeSpan.Zero));
            }

            foreach(int size in dictSizes)
            {
                Stopwatch training = Stopwatch.StartNew();
                byte[] dictionary = DictBuilder.TrainFromBuffer(trainSet, size);
                training.Stop();
                foreach(int level in levels)
                {
                    report.AppendLine(Line(Invariant($"dictionary of {dictionary.Length / 1024:N0} KB"), level, dictionary, testSet, zst, zstDisk, training.Elapsed));
                }
            }

            Directory.CreateDirectory(settings.ResultsFolder);
            string path = Path.Combine(settings.ResultsFolder, "dict-probe.md");
            File.WriteAllText(path, report.ToString());
            Console.WriteLine(report.ToString());
            Console.WriteLine(Invariant($"Written to {path}"));
        }

        private static string Line(string name, int level, byte[] dictionary, byte[][] testSet, long zst, long zstDisk, TimeSpan training)
        {
            byte[][] frames = new byte[testSet.Length][];
            Parallel.For(0, testSet.Length, new ParallelOptions { MaxDegreeOfParallelism = 20 }, () =>
            {
                Compressor compressor = new(level);
                if(dictionary != null)
                {
                    compressor.LoadDictionary(dictionary);
                }

                return compressor;
            }, (i, _, compressor) =>
            {
                frames[i] = compressor.Wrap(testSet[i]).ToArray();
                return compressor;
            }, compressor => compressor.Dispose());

            // one thread, every frame checked, timed on a second pass
            using Decompressor decompressor = new();
            if(dictionary != null)
            {
                decompressor.LoadDictionary(dictionary);
            }

            int decodes = Math.Min(frames.Length, 5000);
            long ticks = 0;
            for(int pass = 0; pass < 2; ++pass)
            {
                long started = Stopwatch.GetTimestamp();
                for(int i = 0; i < decodes; ++i)
                {
                    byte[] back = decompressor.Unwrap(frames[i]).ToArray();
                    if(pass == 0 && !back.AsSpan().SequenceEqual(testSet[i]))
                    {
                        throw new InvalidOperationException("A frame decodes to other bytes.");
                    }
                }

                ticks = Stopwatch.GetTimestamp() - started;
            }

            // a block is its encoding byte and the frame
            long bytes = frames.Sum(frame => (long)frame.Length + 1);
            long disk = frames.Sum(frame => OnDisk(frame.Length + 1));
            double oneCluster = frames.Count(frame => frame.Length + 1 <= 4096) / (double)frames.Length;
            string line = Invariant($"| {name} | {level} | {bytes / 1e6:N1} MB | {bytes / (double)zst:P1} | {disk / 1e6:N1} MB | {disk / (double)zstDisk:P1} | {oneCluster:P1} | {(training > TimeSpan.Zero ? Invariant($"{training.TotalSeconds:N1} s") : string.Empty)} | {Stopwatch.GetElapsedTime(0, ticks).TotalMilliseconds * 1000 / decodes:N1} µs |");
            Console.WriteLine(line);
            return line;
        }

        private static async Task<byte[][]> ArrangeAllAsync(List<string> paths, CancellationToken cancellationToken)
        {
            byte[][] arranged = new byte[paths.Count][];
            await Parallel.ForEachAsync(Enumerable.Range(0, paths.Count), new ParallelOptions { MaxDegreeOfParallelism = 20, CancellationToken = cancellationToken }, async (i, ct) =>
            {
                byte[] file = await File.ReadAllBytesAsync(paths[i], ct).ConfigureAwait(false);
                using MemoryStream source = new(file, writable: false);
                using DecompressionStream zstd = new(source);
                using MemoryStream target = new();
                await zstd.CopyToAsync(target, ct).ConfigureAwait(false);
                byte[] dbn = target.ToArray();
                byte[] shuffled = new byte[dbn.Length];
                if(FastBlock.TryFindRecords(dbn, out int start, out int size, out int count, arranged: false))
                {
                    FastBlock.Arrange(dbn, shuffled, start, size, count);
                }
                else
                {
                    dbn.CopyTo(shuffled, 0);
                }

                arranged[i] = shuffled;
            }).ConfigureAwait(false);
            return arranged;
        }

        private static long OnDisk(long length)
        {
            return Math.Max(4096, (length + 4095) / 4096 * 4096);
        }
    }
}
