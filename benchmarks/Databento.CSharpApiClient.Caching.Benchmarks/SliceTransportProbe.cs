using System;
using System.Buffers.Binary;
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

using ZstdSharp;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// A probe of sliced DbnPack (issue #67) as a transport for 1-second data: the responses a historical API would send, built from real
    /// day files, as one zstd DBN stream in time order across instruments (as Databento sends a multi-symbol response), as one DbnBlock per
    /// instrument-day (DbnPack v1), and as one DbnBlock per instrument's 15-minute slice (v2). Records only, each block and stream with a
    /// bare DBN prelude. Encode is the server's work, decode the client's, both on one core and, for the blocks, in parallel; parsing is
    /// left out. Every response is decoded back and checked against its records.
    /// </summary>
    internal static class SliceTransportProbe
    {
        private const int Prelude = 8;

        private const int TsRecvOffset = 32;

        private const int SliceMinutes = 15;

        private const int Cores = 8;

        public static async Task RunAsync(BenchmarkSettings settings, CancellationToken cancellationToken)
        {
            List<Day> days = Directory.EnumerateFiles(settings.RestoredRoot, "*" + DayFileName.Extension, SearchOption.AllDirectories)
                .Select(path => Day.Of(settings.RestoredRoot, path))
                .Where(day => day != null && day.Schema == "cbbo-1s")
                .ToList();
            Random random = new(settings.Seed);
            StringBuilder report = new();
            report.AppendLine("# Sliced DbnPack as a transport: cbbo-1s").AppendLine();
            report.AppendLine(Invariant($"Responses built from {days.Count:N0} real cbbo-1s day files (OPRA, {days.Min(day => day.Date):yyyy-MM-dd} to {days.Max(day => day.Date):yyyy-MM-dd}). *Stream* is one DBN stream of the response's records, zstd 3, in time order (`ts_recv`, then instrument) as a multi-symbol response arrives. *v1* is one DbnBlock per instrument-day, *v2* one DbnBlock per instrument's {SliceMinutes}-minute slice of `ts_recv` from 00:00 UTC; blocks back to back, a block only for a slice with records. Records only, each stream and block with an 8-byte DBN prelude and no metadata. Encode is the server's compression, decode the client's decompression to DBN; *in parallel* spreads a response's blocks over {Cores} tasks, one response at a time. Parsing, the same work for every encoding, is left out. Every response decoded and checked against its records.")).AppendLine();

            List<Response> oneDay = days.Where(day => day.Size > 0).OrderBy(_ => random.Next()).Take(500)
                .Select(day => new Response(new[] { day }, null)).ToList();
            List<Response> oneHour = oneDay.Select(response => new Response(response.Days, response.Days[0].Date.AddHours(15))).ToList();
            List<Response> chains = days.Where(day => day.Size > 0)
                .GroupBy(day => (Root: ArchiveGroup.Of(day.Dataset, day.Symbol), day.Date))
                .Where(group => group.Count() >= 20)
                .OrderBy(_ => random.Next()).Take(15)
                .Select(group => new Response(group.OrderBy(day => day.Symbol, StringComparer.Ordinal).ToArray(), null)).ToList();

            foreach((string title, List<Response> responses) in new[]
            {
                ("One contract, one day", oneDay),
                ("One contract, one hour (15:00 to 16:00 UTC)", oneHour),
                ("A root's contracts on one day", chains),
            })
            {
                Console.WriteLine(Invariant($"{title}: {responses.Count:N0} responses"));
                await AppendAsync(report, title, responses, cancellationToken).ConfigureAwait(false);
            }

            Directory.CreateDirectory(settings.ResultsFolder);
            string reportPath = Path.Combine(settings.ResultsFolder, "slice-transport-probe.md");
            File.WriteAllText(reportPath, report.ToString());
            Console.WriteLine(report.ToString());
            Console.WriteLine(Invariant($"Written to {reportPath}"));
        }

        private static async Task AppendAsync(StringBuilder report, string title, List<Response> responses, CancellationToken cancellationToken)
        {
            // each response's records per instrument-day, cut to the hour when it asks for one, and all of them in time order
            List<byte[][]> perDay = new();
            List<byte[]> streams = new();
            List<DateTime[]> dates = new();
            long rawBytes = 0;
            long records = 0;
            foreach(Response response in responses)
            {
                byte[][] dayRecords = new byte[response.Days.Length][];
                for(int i = 0; i < response.Days.Length; ++i)
                {
                    byte[] bare = Bare(Decompress(await File.ReadAllBytesAsync(response.Days[i].Path, cancellationToken).ConfigureAwait(false)));
                    dayRecords[i] = response.HourFrom == null ? bare : Cut(bare, response.HourFrom.Value);
                }

                perDay.Add(dayRecords);
                dates.Add(response.Days.Select(day => day.Date).ToArray());
                byte[] stream = Interleave(dayRecords);
                streams.Add(stream);
                rawBytes += stream.Length - Prelude;
                records += (stream.Length - Prelude) / Math.Max(1, RecordSize(stream));
            }

            int contracts = responses.Sum(response => response.Days.Length);
            report.AppendLine(Invariant($"## {title}")).AppendLine();
            report.AppendLine(Invariant($"{responses.Count:N0} responses, {contracts:N0} instrument-days, {records:N0} records, {rawBytes / 1e6:N1} MB of DBN records uncompressed.")).AppendLine();
            report.AppendLine("| Encoding | Blocks | Bytes | Of stream | Encode | Decode | 100 Mb/s | 1 Gb/s | 10 Gb/s |");
            report.AppendLine("|---|--:|--:|--:|--:|--:|--:|--:|--:|");

            List<(string Name, long Blocks, long Bytes, double Encode, double Decode)> rows = new();
            int n = responses.Count;

            (long streamBytes, double streamEncode, double streamDecode) = Measure(n, i => new[] { Compress(streams[i]) }, (i, blocks) => Check(Decompress(blocks[0]), streams[i]), 1);
            rows.Add(("stream, zstd 3", n, streamBytes, streamEncode, streamDecode));

            foreach(bool sliced in new[] { false, true })
            {
                Func<int, byte[][]> source = i => sliced
                    ? perDay[i].SelectMany((day, d) => Slice(day, dates[i][d])).ToArray()
                    : perDay[i];
                byte[][][] pieces = Enumerable.Range(0, n).Select(source).ToArray();
                long blockCount = pieces.Sum(piece => (long)piece.Length);
                string name = sliced ? Invariant($"v2, {SliceMinutes}-minute slices") : "v1, one block per instrument-day";
                foreach(int cores in new[] { 1, Cores })
                {
                    (long bytes, double encode, double decode) = Measure(n, i => EncodeAll(pieces[i], cores), (i, blocks) => CheckAll(blocks, pieces[i], cores), cores);
                    rows.Add((cores == 1 ? name + ", one core" : Invariant($"**{name}, in parallel**"), blockCount, bytes, encode, decode));
                }
            }

            long baseline = rows[0].Bytes;
            foreach((string name, long blocks, long bytes, double encode, double decode) in rows)
            {
                report.AppendLine(Invariant($"| {name} | {blocks:N0} | {bytes / 1e6:N2} MB | {bytes / (double)baseline:P1} | {encode:N0} ms | {decode:N0} ms | {Deliver(bytes, 100e6, encode, decode)} | {Deliver(bytes, 1e9, encode, decode)} | {Deliver(bytes, 10e9, encode, decode)} |"));
                Console.WriteLine(Invariant($"  {name}: {bytes / 1e6:N2} MB, encode {encode:N0} ms, decode {decode:N0} ms"));
            }

            report.AppendLine();
            report.AppendLine("Encode and decode are for all the responses, one after another, best of two passes. The delivery columns add the bytes over that bandwidth to the encode and decode times.").AppendLine();
        }

        private static string Deliver(long bytes, double bitsPerSecond, double encodeMs, double decodeMs)
        {
            return Invariant($"{(bytes * 8 / bitsPerSecond) + ((encodeMs + decodeMs) / 1000):N2} s");
        }

        private static byte[][] EncodeAll(byte[][] pieces, int cores)
        {
            byte[][] blocks = new byte[pieces.Length][];
            if(cores == 1 || pieces.Length == 1)
            {
                for(int i = 0; i < pieces.Length; ++i)
                {
                    blocks[i] = DbnBlock.FromDbn(pieces[i]);
                }
            }
            else
            {
                Parallel.For(0, pieces.Length, new ParallelOptions { MaxDegreeOfParallelism = cores }, i => blocks[i] = DbnBlock.FromDbn(pieces[i]));
            }

            return blocks;
        }

        private static void CheckAll(byte[][] blocks, byte[][] pieces, int cores)
        {
            if(cores == 1 || blocks.Length == 1)
            {
                for(int i = 0; i < blocks.Length; ++i)
                {
                    Check(DbnBlock.ToDbn(blocks[i]), pieces[i]);
                }
            }
            else
            {
                Parallel.For(0, blocks.Length, new ParallelOptions { MaxDegreeOfParallelism = cores }, i => Check(DbnBlock.ToDbn(blocks[i]), pieces[i]));
            }
        }

        /// <summary>
        /// Encodes every response and decodes it back, checking it; the times are the best of two passes
        /// </summary>
        private static (long Bytes, double EncodeMs, double DecodeMs) Measure(int count, Func<int, byte[][]> encode, Action<int, byte[][]> decodeAndCheck, int cores)
        {
            long bytes = 0;
            double bestEncode = double.MaxValue;
            double bestDecode = double.MaxValue;
            for(int pass = 0; pass < 2; ++pass)
            {
                byte[][][] encoded = new byte[count][][];
                Stopwatch watch = Stopwatch.StartNew();
                for(int i = 0; i < count; ++i)
                {
                    encoded[i] = encode(i);
                }

                bestEncode = Math.Min(bestEncode, watch.Elapsed.TotalMilliseconds);
                bytes = encoded.Sum(blocks => blocks.Sum(block => (long)block.Length));
                watch.Restart();
                for(int i = 0; i < count; ++i)
                {
                    decodeAndCheck(i, encoded[i]);
                }

                bestDecode = Math.Min(bestDecode, watch.Elapsed.TotalMilliseconds);
            }

            return (bytes, bestEncode, bestDecode);
        }

        /// <summary>
        /// Cuts an instrument-day's records into its slices, each with a bare prelude; a record earlier than the one before it stays in
        /// that one's slice
        /// </summary>
        private static IEnumerable<byte[]> Slice(byte[] bare, DateTime date)
        {
            int size = RecordSize(bare);
            if(size == 0)
            {
                yield break;
            }

            int count = (bare.Length - Prelude) / size;
            long dayStart = (date - DateTime.UnixEpoch).Ticks * 100;
            long sliceNs = SliceMinutes * 60_000_000_000L;
            int current = -1;
            int first = 0;
            for(int i = 0; i <= count; ++i)
            {
                int slice = i == count ? int.MaxValue : (int)Math.Clamp(((long)BinaryPrimitives.ReadUInt64LittleEndian(bare.AsSpan(Prelude + (i * size) + TsRecvOffset)) - dayStart) / sliceNs, 0, (1440 / SliceMinutes) - 1);
                if(i == count || slice > current)
                {
                    if(i > first)
                    {
                        byte[] piece = new byte[Prelude + ((i - first) * size)];
                        bare.AsSpan(0, Prelude).CopyTo(piece);
                        bare.AsSpan(Prelude + (first * size), (i - first) * size).CopyTo(piece.AsSpan(Prelude));
                        yield return piece;
                    }

                    current = Math.Max(current, slice);
                    first = i;
                }
            }
        }

        private static byte[] Cut(byte[] bare, DateTime from)
        {
            int size = RecordSize(bare);
            if(size == 0)
            {
                return bare;
            }

            long lo = (from - DateTime.UnixEpoch).Ticks * 100;
            long hi = lo + 3_600_000_000_000L;
            List<int> kept = new();
            for(int at = Prelude; at + size <= bare.Length; at += size)
            {
                long ts = (long)BinaryPrimitives.ReadUInt64LittleEndian(bare.AsSpan(at + TsRecvOffset));
                if(ts >= lo && ts < hi)
                {
                    kept.Add(at);
                }
            }

            byte[] cut = new byte[Prelude + (kept.Count * size)];
            bare.AsSpan(0, Prelude).CopyTo(cut);
            for(int i = 0; i < kept.Count; ++i)
            {
                bare.AsSpan(kept[i], size).CopyTo(cut.AsSpan(Prelude + (i * size)));
            }

            return cut;
        }

        private static void Check(byte[] decoded, byte[] expected)
        {
            if(!decoded.AsSpan().SequenceEqual(expected))
            {
                throw new InvalidDataException("A response does not decode to its records.");
            }
        }

        /// <summary>
        /// Merges instrument-days' records into one stream in time order, by <c>ts_recv</c> then instrument id
        /// </summary>
        private static byte[] Interleave(byte[][] dayRecords)
        {
            if(dayRecords.Length == 1)
            {
                return dayRecords[0];
            }

            int size = dayRecords.Select(RecordSize).FirstOrDefault(value => value > 0);
            List<(ulong Ts, uint Instrument, byte[] Source, int Offset)> all = new();
            foreach(byte[] day in dayRecords)
            {
                for(int at = Prelude; size > 0 && at + size <= day.Length; at += size)
                {
                    all.Add((BinaryPrimitives.ReadUInt64LittleEndian(day.AsSpan(at + TsRecvOffset)), BinaryPrimitives.ReadUInt32LittleEndian(day.AsSpan(at + 4)), day, at));
                }
            }

            all.Sort((a, b) => a.Ts != b.Ts ? a.Ts.CompareTo(b.Ts) : a.Instrument.CompareTo(b.Instrument));
            byte[] stream = new byte[Prelude + (all.Count * size)];
            dayRecords[0].AsSpan(0, Prelude).CopyTo(stream);
            for(int i = 0; i < all.Count; ++i)
            {
                all[i].Source.AsSpan(all[i].Offset, size).CopyTo(stream.AsSpan(Prelude + (i * size)));
            }

            return stream;
        }

        private static int RecordSize(byte[] bare)
        {
            return bare.Length > Prelude ? bare[Prelude] * 4 : 0;
        }

        /// <summary>
        /// Gets a DBN's records with a bare prelude, "DBN", the version, and no metadata
        /// </summary>
        private static byte[] Bare(byte[] dbn)
        {
            int start = Prelude + (int)BinaryPrimitives.ReadUInt32LittleEndian(dbn.AsSpan(4));
            byte[] bare = new byte[Prelude + (dbn.Length - start)];
            bare[0] = (byte)'D';
            bare[1] = (byte)'B';
            bare[2] = (byte)'N';
            bare[3] = dbn[3];
            dbn.AsSpan(start).CopyTo(bare.AsSpan(Prelude));
            return bare;
        }

        private static byte[] Compress(byte[] data)
        {
            using Compressor compressor = new(DbnBlock.CompressionLevel);
            return compressor.Wrap(data).ToArray();
        }

        private static byte[] Decompress(byte[] compressed)
        {
            using MemoryStream source = new(compressed, writable: false);
            using DecompressionStream zstd = new(source);
            using MemoryStream target = new();
            zstd.CopyTo(target);
            return target.ToArray();
        }

        /// <param name="HourFrom">The start of the hour the response asks for, or <c>null</c> for whole days</param>
        private sealed record Response(Day[] Days, DateTime? HourFrom);

        private sealed record Day(string Path, string Dataset, string Schema, string Symbol, DateTime Date, long Size)
        {
            public static Day Of(string root, string path)
            {
                string[] parts = System.IO.Path.GetRelativePath(root, path).Split(System.IO.Path.DirectorySeparatorChar);
                return parts.Length == 6 && DayFileName.TryParse(parts[5], CacheMetadata.UtcCutoff, out string symbol, out DateTime date)
                    ? new Day(path, parts[0], parts[1], symbol, date, new FileInfo(path).Length > 1000 ? new FileInfo(path).Length : 0)
                    : null;
            }
        }
    }
}
