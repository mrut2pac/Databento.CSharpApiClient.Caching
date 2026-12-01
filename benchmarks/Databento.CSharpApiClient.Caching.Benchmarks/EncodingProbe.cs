using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Cache;

using ZstdSharp;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// A probe of block encodings on real data (issue #68): shuffle only, delta then shuffle (encoding 1), zigzag delta then shuffle, and a per-word delta then shuffle, each
    /// over the records' 8-byte words, then zstd. It gives sizes at several levels for whole-day blocks and, when slices are asked for,
    /// for 15-minute slice blocks, every block decoded back and checked byte for byte; the compressed size of each 8-byte word of the
    /// record on its own; and encode and decode times with 1 and 8 threads.
    /// </summary>
    internal static class EncodingProbe
    {
        private const int TsRecvOffset = 32;

        private static readonly string[] Names = { "shuffle only", "delta, then shuffle (encoding 1, today)", "zigzag delta, then shuffle", "per-word delta, then shuffle" };

        // the transform of each 8-byte word of an 80-byte CBBO record for the per-word encoding: 0 none, 1 delta, 2 zigzag delta
        private static readonly int[] CbboKinds = { 0, 1, 2, 0, 1, 0, 2, 2, 0, 0 };

        private static readonly string[] CbboWords =
        {
            "@0 length, rtype, publisher, instrument", "@8 ts_event", "@16 price", "@24 size, action, side, flags, depth", "@32 ts_recv",
            "@40 ts_in_delta, sequence", "@48 bid_px", "@56 ask_px", "@64 bid_sz, ask_sz", "@72 bid_pb, ask_pb",
        };

        public static async Task RunAsync(BenchmarkSettings settings, CancellationToken cancellationToken)
        {
            string schema = Environment.GetEnvironmentVariable("PROBE_SCHEMA") ?? "cbbo-1m";
            int maxDays = Env("PROBE_DAYS", int.MaxValue);
            int timed = Env("PROBE_READS", 2000);
            int sliceMinutes = Env("PROBE_SLICE", 0);
            int[] levels = (Environment.GetEnvironmentVariable("PROBE_LEVELS") ?? "3,9,19").Split(',').Select(int.Parse).ToArray();
            Random random = new(settings.Seed);

            List<string> all = Directory.EnumerateFiles(Path.Combine(settings.RestoredRoot, "OPRA.PILLAR", schema), "*" + DayFileName.Extension, SearchOption.AllDirectories)
                .Where(path => DayFileName.TryParse(Path.GetFileName(path), CacheMetadata.UtcCutoff, out _, out _))
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToList();
            List<string> days = all.OrderBy(_ => random.Next()).Take(maxDays).ToList();
            Console.WriteLine(Invariant($"{all.Count:N0} {schema} days, {days.Count:N0} used, slices of {sliceMinutes} minutes, levels {string.Join(",", levels)}"));
            Check();

            // sizes: every day, every encoding and level, every block decoded back and compared
            int e = Names.Length;
            long[,] wholeBytes = new long[e, levels.Length];
            long[,] wholeDisk = new long[e, levels.Length];
            long[,] sliceBytes = new long[e, levels.Length];
            long[,] encodeTicks = new long[e, levels.Length];
            long zst = 0, zstDisk = 0, dbnBytes = 0, records = 0, slices = 0, mismatches = 0;
            object gate = new();
            Stopwatch wall = Stopwatch.StartNew();
            int done = 0;
            await Parallel.ForEachAsync(days, new ParallelOptions { MaxDegreeOfParallelism = 20, CancellationToken = cancellationToken }, async (path, ct) =>
            {
                byte[] file = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
                byte[] dbn = Decompress(file);
                DateTime date = DateFromName(path);
                List<byte[]> units = sliceMinutes > 0 ? Slices(dbn, date, sliceMinutes) : null;
                long[,] whole = new long[e, levels.Length], disk = new long[e, levels.Length], sliced = new long[e, levels.Length], ticks = new long[e, levels.Length];
                long bad = 0;
                for(int x = 0; x < e; ++x)
                {
                    for(int l = 0; l < levels.Length; ++l)
                    {
                        long started = Stopwatch.GetTimestamp();
                        byte[] block = Encode(dbn, x, levels[l]);
                        ticks[x, l] += Stopwatch.GetTimestamp() - started;
                        whole[x, l] = block.Length;
                        disk[x, l] = OnDisk(block.Length);
                        bad += Decode(block).AsSpan().SequenceEqual(dbn) ? 0 : 1;
                        if(units != null)
                        {
                            foreach(byte[] unit in units)
                            {
                                byte[] piece = Encode(unit, x, levels[l]);
                                sliced[x, l] += piece.Length;
                                bad += Decode(piece).AsSpan().SequenceEqual(unit) ? 0 : 1;
                            }
                        }
                    }
                }

                lock(gate)
                {
                    for(int x = 0; x < e; ++x)
                    {
                        for(int l = 0; l < levels.Length; ++l)
                        {
                            wholeBytes[x, l] += whole[x, l];
                            wholeDisk[x, l] += disk[x, l];
                            sliceBytes[x, l] += sliced[x, l];
                            encodeTicks[x, l] += ticks[x, l];
                        }
                    }

                    zst += file.Length;
                    zstDisk += OnDisk(file.Length);
                    dbnBytes += dbn.Length;
                    records += RecordCount(dbn);
                    slices += units?.Count - 1 ?? 0;
                    mismatches += bad;
                    if(++done % 2000 == 0)
                    {
                        Console.WriteLine(Invariant($"{done:N0} of {days.Count:N0} days, {wall.Elapsed.TotalSeconds:N0} s"));
                    }
                }
            }).ConfigureAwait(false);

            if(mismatches > 0)
            {
                throw new InvalidOperationException(Invariant($"{mismatches} blocks decode to other bytes."));
            }

            StringBuilder report = new();
            report.AppendLine(Invariant($"# Block encodings on real data: OPRA.PILLAR {schema}")).AppendLine();
            report.AppendLine(Invariant($"{days.Count:N0} symbol-days of real data ({all.Count:N0} restored), {dbnBytes / 1e6:N1} MB of DBN, {dbnBytes / (double)days.Count / 1e3:N1} KB and {records / (double)days.Count:N0} records a symbol-day on average. Each day's DBN, decompressed from its `.dbn.zst` day file, encoded as a block each of these ways, at each level; every block decoded back to the exact DBN: 0 differ. The three encodings work on each record's 8-byte words, then shuffle the bytes into planes (byte j of record i goes to j × count + i), then compress with zstd; the header is kept as is:")).AppendLine();
            report.AppendLine("- **Shuffle only:** the words as they are.");
            report.AppendLine("- **Delta, then shuffle:** each word minus the same word of the record before, wrapping, as encoding 1 does today.");
            report.AppendLine("- **Zigzag delta, then shuffle:** that difference read as signed and zigzagged, (d << 1) ^ (d >> 63), so -1 is 1, 1 is 2, -2 is 3: a fall leaves the high byte planes 0x00 where encoding 1 fills them with 0xFF.");
            report.AppendLine("- **Per-word delta, then shuffle:** for a CBBO record, delta on `ts_event` and `ts_recv`, zigzag delta on `price`, `bid_px` and `ask_px`, the other words as they are, chosen from the by-word table below on a smoke run of 1-second days.").AppendLine();
            report.AppendLine("## Sizes").AppendLine();
            report.AppendLine(Invariant($"Whole-day blocks, as `.dbnblock` day files. On disk is each file rounded up to whole 4,096-byte clusters. `.dbn.zst` day files: {zst / 1e6:N1} MB, {zstDisk / 1e6:N1} MB on disk. Encode is the CPU time of encoding every day once, summed over threads.")).AppendLine();
            report.AppendLine("| Encoding | Level | Bytes | Of `.dbn.zst` | On disk | Of `.dbn.zst` on disk | Encode |");
            report.AppendLine("|---|--:|--:|--:|--:|--:|--:|");
            for(int l = 0; l < levels.Length; ++l)
            {
                for(int x = 0; x < e; ++x)
                {
                    report.AppendLine(Invariant($"| {Names[x]} | {levels[l]} | {wholeBytes[x, l] / 1e6:N1} MB | {wholeBytes[x, l] / (double)zst:P1} | {wholeDisk[x, l] / 1e6:N1} MB | {wholeDisk[x, l] / (double)zstDisk:P1} | {Stopwatch.GetElapsedTime(0, encodeTicks[x, l]).TotalSeconds:N0} s |"));
                }
            }

            if(sliceMinutes > 0)
            {
                report.AppendLine().AppendLine(Invariant($"Blocks of {sliceMinutes}-minute slices of `ts_recv`, {slices / (double)days.Count:N1} a day, plus the header's block, as a one-day pack holds them (its index and trailer, the same for every encoding, left out).")).AppendLine();
                report.AppendLine("| Encoding | Level | Bytes | Of `.dbn.zst` |");
                report.AppendLine("|---|--:|--:|--:|");
                for(int l = 0; l < levels.Length; ++l)
                {
                    for(int x = 0; x < e; ++x)
                    {
                        report.AppendLine(Invariant($"| {Names[x]} | {levels[l]} | {sliceBytes[x, l] / 1e6:N1} MB | {sliceBytes[x, l] / (double)zst:P1} |"));
                    }
                }
            }

            // the timed sample, held in memory
            List<string> sample = days.Take(timed).ToList();
            byte[][] dbns = new byte[sample.Count][];
            await Parallel.ForEachAsync(Enumerable.Range(0, sample.Count), new ParallelOptions { MaxDegreeOfParallelism = 20, CancellationToken = cancellationToken }, async (i, ct) =>
            {
                dbns[i] = Decompress(await File.ReadAllBytesAsync(sample[i], ct).ConfigureAwait(false));
            }).ConfigureAwait(false);

            WordSection(report, schema, dbns, levels[0]);

            report.AppendLine().AppendLine("## Encode and decode times").AppendLine();
            report.AppendLine(Invariant($"{sample.Count:N0} of the days, whole-day blocks at level {levels[0]}, from bytes in memory, timed on a second pass after an untimed one. Decode is decompressing the frame into a buffer of its stated size and undoing the shuffle and the delta, 8 records by 8 bytes at a time in registers, for each encoding alike. With 8 threads, the days are shared out among them; the mean is per day on its thread.")).AppendLine();
            report.AppendLine("| Encoding | Step | Threads | Mean | p50 | p99 | Days/s |");
            report.AppendLine("|---|---|--:|--:|--:|--:|--:|");
            for(int x = 0; x < e; ++x)
            {
                byte[][] blocks = dbns.Select(dbn => Encode(dbn, x, levels[0])).ToArray();
                foreach(int threads in new[] { 1, 8 })
                {
                    report.AppendLine(Time(Names[x], "encode", threads, dbns.Length, i => Encode(dbns[i], x, levels[0]).Length));
                    report.AppendLine(Time(Names[x], "decode", threads, dbns.Length, i => Decode(blocks[i]).Length));
                }
            }

            Directory.CreateDirectory(settings.ResultsFolder);
            string reportPath = Path.Combine(settings.ResultsFolder, "encoding-probe.md");
            File.WriteAllText(reportPath, report.ToString());
            Console.WriteLine(report.ToString());
            Console.WriteLine(Invariant($"Written to {reportPath}"));
        }

        /// <summary>
        /// Each 8-byte word of the record on its own: its 8 planes compressed as one frame, for every encoding, which shows where each
        /// encoding wins and what a block choosing the best encoding per word would take
        /// </summary>
        private static void WordSection(StringBuilder report, string schema, byte[][] dbns, int level)
        {
            int size = 0;
            foreach(byte[] dbn in dbns)
            {
                if(FastBlock.TryFindRecords(dbn, out _, out int s, out int c, arranged: false) && c > 0)
                {
                    size = s;
                    break;
                }
            }

            if(size == 0)
            {
                return;
            }

            int words = size / 8;
            int e = Names.Length;
            long[,] bytes = new long[e, words];
            long[] best = new long[words];
            object gate = new();
            Parallel.For(0, dbns.Length, new ParallelOptions { MaxDegreeOfParallelism = 20 }, () => new Compressor(level), (i, _, compressor) =>
            {
                byte[] dbn = dbns[i];
                if(!FastBlock.TryFindRecords(dbn, out int start, out int s, out int count, arranged: false) || s != size || count == 0)
                {
                    return compressor;
                }

                long[,] mine = new long[e, words];
                byte[] arranged = new byte[dbn.Length];
                for(int x = 0; x < e; ++x)
                {
                    Arrange(dbn, arranged, start, size, count, x);
                    for(int w = 0; w < words; ++w)
                    {
                        mine[x, w] = compressor.Wrap(arranged.AsSpan(start + (w * 8 * count), 8 * count)).Length;
                    }
                }

                lock(gate)
                {
                    for(int w = 0; w < words; ++w)
                    {
                        long least = long.MaxValue;
                        for(int x = 0; x < e; ++x)
                        {
                            bytes[x, w] += mine[x, w];
                            least = Math.Min(least, mine[x, w]);
                        }

                        best[w] += least;
                    }
                }

                return compressor;
            }, compressor => compressor.Dispose());

            report.AppendLine().AppendLine("## By word of the record").AppendLine();
            report.AppendLine(Invariant($"The same {dbns.Length:N0} days at level {level}: each 8-byte word's 8 planes compressed as a frame of their own, summed over the days, in KB. Smallest in bold. Best per word adds up the smallest of each word in each day, as a block that chose its encoding per word would; compressed apart, the words don't add up to a whole block's size.")).AppendLine();
            report.AppendLine("| Word | " + string.Join(" | ", Names) + " |");
            report.AppendLine("|---|" + string.Concat(Enumerable.Repeat("--:|", e)));
            for(int w = 0; w < words; ++w)
            {
                long least = Enumerable.Range(0, e).Min(x => bytes[x, w]);
                string label = schema.StartsWith("cbbo", StringComparison.Ordinal) && words == CbboWords.Length ? CbboWords[w] : Invariant($"@{w * 8}");
                report.AppendLine(Invariant($"| {label} | ") + string.Join(" | ", Enumerable.Range(0, e).Select(x => bytes[x, w] == least ? Invariant($"**{bytes[x, w] / 1e3:N0}**") : Invariant($"{bytes[x, w] / 1e3:N0}"))) + " |");
            }

            report.AppendLine(Invariant($"| all words | ") + string.Join(" | ", Enumerable.Range(0, e).Select(x => Invariant($"{Enumerable.Range(0, words).Sum(w => bytes[x, w]) / 1e3:N0}"))) + " |");
            report.AppendLine().AppendLine(Invariant($"Best per word: {best.Sum() / 1e3:N0} KB."));
        }

        private static string Time(string name, string step, int threads, int count, Func<int, int> work)
        {
            double[] ms = new double[count];
            long wallTicks = 0;
            for(int pass = 0; pass < 2; ++pass)
            {
                long started = Stopwatch.GetTimestamp();
                Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = threads }, i =>
                {
                    long t = Stopwatch.GetTimestamp();
                    work(i);
                    ms[i] = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
                });
                wallTicks = Stopwatch.GetTimestamp() - started;
            }

            double[] sorted = ms.OrderBy(v => v).ToArray();
            string line = Invariant($"| {name} | {step} | {threads} | {ms.Average():N3} ms | {sorted[sorted.Length / 2]:N3} ms | {sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * 0.99))]:N3} ms | {count / Stopwatch.GetElapsedTime(0, wallTicks).TotalSeconds:N0} |");
            Console.WriteLine(line);
            return line;
        }

        /// <summary>
        /// Encodes DBN, or records of no metadata, as a block: the encoding's byte (its index + 1, or 0 when the records are not of one
        /// size), the record size / 4, then a zstd frame of the arranged bytes that states its size
        /// </summary>
        private static byte[] Encode(byte[] dbn, int encoding, int level)
        {
            bool records = TryFind(dbn, out int start, out int size, out int count);
            byte[] arranged = ArrayPool<byte>.Shared.Rent(dbn.Length);
            try
            {
                if(records)
                {
                    Arrange(dbn, arranged, start, size, count, encoding);
                }
                else
                {
                    dbn.CopyTo(arranged, 0);
                }

                using Compressor compressor = new(level);
                byte[] buffer = new byte[Compressor.GetCompressBound(dbn.Length) + 2];
                buffer[0] = (byte)(records ? encoding + 1 : 0);
                buffer[1] = (byte)(size / 4);
                int written = compressor.Wrap(arranged.AsSpan(0, dbn.Length), buffer.AsSpan(2));
                return buffer.AsSpan(0, written + 2).ToArray();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(arranged);
            }
        }

        private static byte[] Decode(byte[] block)
        {
            byte[] decompressed = FastBlock.Decompress(block.AsSpan(2), out int length);
            try
            {
                if(block[0] == 0)
                {
                    return decompressed.AsSpan(0, length).ToArray();
                }

                // the record size is in the block's second byte: a zigzagged first plane no longer starts with it
                ReadOnlySpan<byte> arranged = decompressed.AsSpan(0, length);
                bool dbnHeader = length >= 8 && arranged[0] == (byte)'D' && arranged[1] == (byte)'B' && arranged[2] == (byte)'N';
                int start = dbnHeader ? 8 + (int)BinaryPrimitives.ReadUInt32LittleEndian(arranged[4..]) : 0;
                int size = block[1] * 4;
                int count = (length - start) / size;
                byte[] dbn = GC.AllocateUninitializedArray<byte>(length);
                arranged[..start].CopyTo(dbn);
                Restore(arranged[start..], dbn.AsSpan(start), size, count, block[0] - 1);
                return dbn;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(decompressed);
            }
        }

        /// <summary>
        /// Finds the records of a DBN, or of records with no metadata (a slice): those start at 0 and their size is the first byte × 4
        /// </summary>
        private static bool TryFind(ReadOnlySpan<byte> bytes, out int start, out int size, out int count)
        {
            if(bytes.Length >= 3 && bytes[0] == (byte)'D' && bytes[1] == (byte)'B' && bytes[2] == (byte)'N')
            {
                return FastBlock.TryFindRecords(bytes, out start, out size, out count, arranged: false) && count > 0;
            }

            start = 0;
            size = bytes.Length > 0 ? bytes[0] * 4 : 0;
            count = size > 0 && size % 8 == 0 && bytes.Length % size == 0 ? bytes.Length / size : 0;
            return count > 0;
        }

        private static void Arrange(ReadOnlySpan<byte> dbn, Span<byte> arranged, int start, int size, int count, int encoding)
        {
            switch(encoding)
            {
                case 0:
                    Arrange<Plain>(dbn, arranged, start, size, count);
                    break;
                case 1:
                    Arrange<Delta>(dbn, arranged, start, size, count);
                    break;
                case 2:
                    Arrange<ZigzagDelta>(dbn, arranged, start, size, count);
                    break;
                default:
                    for(int w = 0; w < size / 8; ++w)
                    {
                        switch(Kind(size, w))
                        {
                            case 0:
                                Arrange<Plain>(dbn, arranged, start, size, count, w, w + 1);
                                break;
                            case 1:
                                Arrange<Delta>(dbn, arranged, start, size, count, w, w + 1);
                                break;
                            default:
                                Arrange<ZigzagDelta>(dbn, arranged, start, size, count, w, w + 1);
                                break;
                        }
                    }

                    break;
            }
        }

        /// <summary>
        /// The per-word encoding's transform of a word: CBBO's choice for an 80-byte record, delta for any other size
        /// </summary>
        private static int Kind(int size, int word)
        {
            return size == 80 ? CbboKinds[word] : 1;
        }

        private static void Restore(ReadOnlySpan<byte> planes, Span<byte> records, int size, int count, int encoding)
        {
            switch(encoding)
            {
                case 0:
                    Restore<Plain>(planes, records, size, count);
                    break;
                case 1:
                    Restore<Delta>(planes, records, size, count);
                    break;
                case 2:
                    Restore<ZigzagDelta>(planes, records, size, count);
                    break;
                default:
                    for(int w = 0; w < size / 8; ++w)
                    {
                        switch(Kind(size, w))
                        {
                            case 0:
                                Restore<Plain>(planes, records, size, count, w, w + 1);
                                break;
                            case 1:
                                Restore<Delta>(planes, records, size, count, w, w + 1);
                                break;
                            default:
                                Restore<ZigzagDelta>(planes, records, size, count, w, w + 1);
                                break;
                        }
                    }

                    break;
            }
        }

        /// <summary>
        /// Arranges records as <see cref="FastBlock.Arrange"/> does, each word put through the transform before the shuffle
        /// </summary>
        private static void Arrange<T>(ReadOnlySpan<byte> dbn, Span<byte> arranged, int start, int size, int count, int fromWord = 0, int toWord = -1)
            where T : struct, ITransform
        {
            dbn[..start].CopyTo(arranged);
            ReadOnlySpan<byte> records = dbn[start..];
            Span<byte> planes = arranged[start..];
            int words = size / 8;
            toWord = toWord < 0 ? words : toWord;
            int full = count & ~7;
            ref byte rec = ref MemoryMarshal.GetReference(records);
            ref byte pl = ref MemoryMarshal.GetReference(planes);
            for(int r0 = 0; r0 < full; r0 += 8)
            {
                for(int w = fromWord; w < toWord; ++w)
                {
                    int o = (r0 * size) + (w * 8);
                    ulong previous = r0 == 0 ? 0 : Load(ref rec, o - size);
                    ulong x0 = Load(ref rec, o);
                    ulong x1 = Load(ref rec, o + size);
                    ulong x2 = Load(ref rec, o + (2 * size));
                    ulong x3 = Load(ref rec, o + (3 * size));
                    ulong x4 = Load(ref rec, o + (4 * size));
                    ulong x5 = Load(ref rec, o + (5 * size));
                    ulong x6 = Load(ref rec, o + (6 * size));
                    ulong x7 = Load(ref rec, o + (7 * size));
                    ulong d0 = T.Forward(x0, previous);
                    ulong d1 = T.Forward(x1, x0);
                    ulong d2 = T.Forward(x2, x1);
                    ulong d3 = T.Forward(x3, x2);
                    ulong d4 = T.Forward(x4, x3);
                    ulong d5 = T.Forward(x5, x4);
                    ulong d6 = T.Forward(x6, x5);
                    ulong d7 = T.Forward(x7, x6);
                    FastBlock.Transpose(ref d0, ref d1, ref d2, ref d3, ref d4, ref d5, ref d6, ref d7);
                    int p = (w * 8 * count) + r0;
                    Store(ref pl, p, d0);
                    Store(ref pl, p + count, d1);
                    Store(ref pl, p + (2 * count), d2);
                    Store(ref pl, p + (3 * count), d3);
                    Store(ref pl, p + (4 * count), d4);
                    Store(ref pl, p + (5 * count), d5);
                    Store(ref pl, p + (6 * count), d6);
                    Store(ref pl, p + (7 * count), d7);
                }
            }

            for(int r = full; r < count; ++r)
            {
                for(int w = fromWord; w < toWord; ++w)
                {
                    int o = (r * size) + (w * 8);
                    ulong d = T.Forward(BinaryPrimitives.ReadUInt64LittleEndian(records[o..]), r == 0 ? 0 : BinaryPrimitives.ReadUInt64LittleEndian(records[(o - size)..]));
                    for(int k = 0; k < 8; ++k)
                    {
                        planes[(((w * 8) + k) * count) + r] = (byte)(d >> (8 * k));
                    }
                }
            }
        }

        private static void Restore<T>(ReadOnlySpan<byte> planes, Span<byte> records, int size, int count, int fromWord = 0, int toWord = -1)
            where T : struct, ITransform
        {
            int words = size / 8;
            toWord = toWord < 0 ? words : toWord;
            Span<ulong> last = stackalloc ulong[words];
            last.Clear();
            int full = count & ~7;
            ref byte pl = ref MemoryMarshal.GetReference(planes);
            ref byte rec = ref MemoryMarshal.GetReference(records);
            for(int r0 = 0; r0 < full; r0 += 8)
            {
                for(int w = fromWord; w < toWord; ++w)
                {
                    int p = (w * 8 * count) + r0;
                    ulong x0 = Load(ref pl, p);
                    ulong x1 = Load(ref pl, p + count);
                    ulong x2 = Load(ref pl, p + (2 * count));
                    ulong x3 = Load(ref pl, p + (3 * count));
                    ulong x4 = Load(ref pl, p + (4 * count));
                    ulong x5 = Load(ref pl, p + (5 * count));
                    ulong x6 = Load(ref pl, p + (6 * count));
                    ulong x7 = Load(ref pl, p + (7 * count));
                    FastBlock.Transpose(ref x0, ref x1, ref x2, ref x3, ref x4, ref x5, ref x6, ref x7);
                    int o = (r0 * size) + (w * 8);
                    ulong s = last[w];
                    s = T.Back(x0, s);
                    Store(ref rec, o, s);
                    s = T.Back(x1, s);
                    Store(ref rec, o + size, s);
                    s = T.Back(x2, s);
                    Store(ref rec, o + (2 * size), s);
                    s = T.Back(x3, s);
                    Store(ref rec, o + (3 * size), s);
                    s = T.Back(x4, s);
                    Store(ref rec, o + (4 * size), s);
                    s = T.Back(x5, s);
                    Store(ref rec, o + (5 * size), s);
                    s = T.Back(x6, s);
                    Store(ref rec, o + (6 * size), s);
                    s = T.Back(x7, s);
                    Store(ref rec, o + (7 * size), s);
                    last[w] = s;
                }
            }

            for(int r = full; r < count; ++r)
            {
                for(int w = fromWord; w < toWord; ++w)
                {
                    ulong d = 0;
                    for(int k = 0; k < 8; ++k)
                    {
                        d |= (ulong)planes[(((w * 8) + k) * count) + r] << (8 * k);
                    }

                    last[w] = T.Back(d, last[w]);
                    BinaryPrimitives.WriteUInt64LittleEndian(records[((r * size) + (w * 8))..], last[w]);
                }
            }
        }

        /// <summary>
        /// Checks each encoding on invented records: rising, falling, flat, extreme and random words, and a count not a multiple of 8
        /// </summary>
        private static void Check()
        {
            Random random = new(7);
            foreach(int count in new[] { 1, 7, 8, 9, 63, 1000 })
            {
                byte[] records = new byte[count * 16];
                for(int r = 0; r < count; ++r)
                {
                    Span<byte> record = records.AsSpan(r * 16, 16);
                    record[0] = 4;
                    BinaryPrimitives.WriteUInt64LittleEndian(record[8..], (r % 4) switch
                    {
                        0 => (ulong)(1000 - r),
                        1 => ulong.MaxValue - (ulong)r,
                        2 => (ulong)random.NextInt64(),
                        _ => 0x8000000000000000UL + (ulong)r,
                    });
                }

                for(int x = 0; x < Names.Length; ++x)
                {
                    if(!Decode(Encode(records, x, 3)).AsSpan().SequenceEqual(records))
                    {
                        throw new InvalidOperationException(Invariant($"{Names[x]} does not round-trip {count} invented records."));
                    }
                }
            }
        }

        private static List<byte[]> Slices(byte[] dbn, DateTime date, int minutes)
        {
            List<byte[]> units = new();
            if(!FastBlock.TryFindRecords(dbn, out int start, out int size, out int count, arranged: false))
            {
                units.Add(dbn);
                return units;
            }

            units.Add(dbn.AsSpan(0, start).ToArray());
            long dayStart = (date - DateTime.UnixEpoch).Ticks * 100;
            long sliceNs = minutes * 60_000_000_000L;
            int lastSlice = (1440 / minutes) - 1;
            int current = -1;
            int first = 0;
            for(int i = 0; i <= count; ++i)
            {
                int slice = i == count ? int.MaxValue : Math.Clamp((int)Math.Max(0, ((long)BinaryPrimitives.ReadUInt64LittleEndian(dbn.AsSpan(start + (i * size) + TsRecvOffset)) - dayStart) / sliceNs), 0, lastSlice);
                if(i == count || slice > current)
                {
                    if(i > first)
                    {
                        units.Add(dbn.AsSpan(start + (first * size), (i - first) * size).ToArray());
                    }

                    current = slice;
                    first = i;
                }
            }

            return units;
        }

        private static DateTime DateFromName(string path)
        {
            DayFileName.TryParse(Path.GetFileName(path), CacheMetadata.UtcCutoff, out _, out DateTime date);
            return DateTime.SpecifyKind(date.Date, DateTimeKind.Utc);
        }

        private static byte[] Decompress(byte[] file)
        {
            using MemoryStream source = new(file, writable: false);
            using DecompressionStream zstd = new(source);
            using MemoryStream target = new();
            zstd.CopyTo(target);
            return target.ToArray();
        }

        private static int RecordCount(byte[] dbn)
        {
            return FastBlock.TryFindRecords(dbn, out _, out _, out int count, arranged: false) ? count : 0;
        }

        private static long OnDisk(long length)
        {
            return Math.Max(4096, (length + 4095) / 4096 * 4096);
        }

        private static int Env(string name, int fallback)
        {
            return int.TryParse(Environment.GetEnvironmentVariable(name), out int value) ? value : fallback;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong Load(ref byte origin, int offset)
        {
            return Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref origin, offset));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Store(ref byte origin, int offset, ulong value)
        {
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref origin, offset), value);
        }

        private interface ITransform
        {
            /// <summary>
            /// What is stored for a word, given the same word of the record before
            /// </summary>
            static abstract ulong Forward(ulong value, ulong previous);

            /// <summary>
            /// The word back from what was stored, given the word of the record before
            /// </summary>
            static abstract ulong Back(ulong stored, ulong previous);
        }

        private readonly struct Plain : ITransform
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static ulong Forward(ulong value, ulong previous) => value;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static ulong Back(ulong stored, ulong previous) => stored;
        }

        private readonly struct Delta : ITransform
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static ulong Forward(ulong value, ulong previous) => value - previous;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static ulong Back(ulong stored, ulong previous) => previous + stored;
        }

        private readonly struct ZigzagDelta : ITransform
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static ulong Forward(ulong value, ulong previous)
            {
                long d = (long)(value - previous);
                return (ulong)((d << 1) ^ (d >> 63));
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static ulong Back(ulong stored, ulong previous) => previous + ((stored >> 1) ^ (0UL - (stored & 1)));
        }
    }
}
