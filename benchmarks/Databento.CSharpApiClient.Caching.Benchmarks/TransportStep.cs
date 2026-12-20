using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Archive.DbnPack;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// Measures what a server and a client would gain by sending historical responses as DbnBlocks instead of DBN compressed with zstd, on a real cache's reference day files: for each
    /// dataset and schema, responses of a symbol's hour, a symbol's day, a symbol's month and an option root's chain on a day, each sent both ways on one core (see <see cref="TransportMeasurer"/>)
    /// </summary>
    internal static class TransportStep
    {
        /// <summary>
        /// Sends the responses of every dataset and schema of the reference and saves what each shape took as the run's <c>transport</c> result
        /// </summary>
        public static async Task RunAsync(BenchmarkSettings settings, RealCache reference, CancellationToken cancellationToken)
        {
            Console.WriteLine(Invariant($"Sending responses from {settings.ReferenceRoot}, at zstd levels {string.Join(", ", settings.TransportLevels)} and as blocks"));
            using ResourceSampler sampler = new();
            using ProgressWatch<string> progress = new(seen => Console.WriteLine(Invariant($"{DateTime.Now:HH:mm:ss} transport: {seen}")));
            StepResult result = new()
            {
                Name = "transport",
                PackageVersion = QueryStep.PackageVersion(),
                Transport = new List<TransportResult>(),
            };

            bool hinted = false;
            for(int index = 0; index < reference.Groups.Count; ++index)
            {
                SchemaGroup group = reference.Groups[index];
                RecordSchema schema = RecordSchema.Get(group.Schema);
                if(schema.IsOrderBook)
                {
                    // a response of a day, a month or a chain of it would be several GB of records in memory at once
                    Console.WriteLine(Invariant($"  {group.Dataset} {group.Schema} is an order book's: its responses are not measured"));
                    continue;
                }

                using StoredBlocks stored = await StoredBlocks.OpenAsync(settings.CacheRoot, group.Dataset, group.Schema, cancellationToken).ConfigureAwait(false);
                if(stored.IsEmpty && !hinted)
                {
                    hinted = true;
                    Console.WriteLine("  No DbnPack file in the cache, so no stored blocks are sent; compact it to DbnPack first to send them");
                }

                foreach(TransportShape shape in TransportResponses.Pick(group, settings.TransportResponses, settings.Seed + index))
                {
                    // an hour asks for less than a stored unit only where a day is stored whole; a 1-second hour is four whole 15-minute slices
                    bool cutOnServer = shape.Name == "hour" && DbnPackArchive.GetSliceLength(group.Schema) == DbnPackSliceLength.Day;
                    bool filesWarm = false;
                    bool storedWarm = false;
                    bool cutWarm = false;
                    bool cutBlocksWarm = false;
                    using TransportMeasurer measurer = new(settings.TransportLevels, DbnPackArchive.GetWordTransforms(group.Schema), DbnPackArchive.GetBlockEncoding(group.Schema));
                    for(int sent = 0; sent < shape.Responses.Count; ++sent)
                    {
                        IReadOnlyList<SymbolDay> response = shape.Responses[sent];
                        TransportDay[] days = new TransportDay[response.Count];
                        string[] paths = new string[response.Count];
                        for(int day = 0; day < days.Length; ++day)
                        {
                            string path = reference.PathOf(response[day]);
                            paths[day] = path;
                            days[day] = shape.Name == "hour"
                                ? await schema.ReadTransportHourAsync(response[day], path, unchecked((settings.Seed * 397) ^ sent), cancellationToken).ConfigureAwait(false)
                                : await schema.ReadTransportDayAsync(response[day], path, cancellationToken).ConfigureAwait(false);
                        }

                        // the first response is sent once untimed, so no level's first timed encode pays for compiling its code
                        if(sent == 0)
                        {
                            measurer.WarmUp(days);
                        }

                        measurer.Add(days);
                        if(!filesWarm)
                        {
                            measurer.AddStoredDayFiles(days, await ReadDayFilesAsync(paths, cancellationToken).ConfigureAwait(false), 0, count: false);
                            filesWarm = true;
                        }

                        long filesStart = Stopwatch.GetTimestamp();
                        byte[][] files = await ReadDayFilesAsync(paths, cancellationToken).ConfigureAwait(false);
                        measurer.AddStoredDayFiles(days, files, Stopwatch.GetTimestamp() - filesStart);
                        StoredRead[] reads = null;
                        if(!stored.IsEmpty)
                        {
                            // warmed on the first response whose stored blocks there are, so no timed one runs cold
                            StoredRead[] warmUp = storedWarm ? null : await ReadStoredAsync(stored, days, cancellationToken).ConfigureAwait(false);
                            if(warmUp != null && !warmUp.Contains(null))
                            {
                                measurer.AddStored(days, warmUp, 0, count: false);
                                storedWarm = true;
                            }

                            long start = Stopwatch.GetTimestamp();
                            reads = await ReadStoredAsync(stored, days, cancellationToken).ConfigureAwait(false);
                            long read = Stopwatch.GetTimestamp() - start;
                            if(reads.Contains(null))
                            {
                                measurer.SkipStored(hour: cutOnServer);
                                reads = null;
                            }
                            else
                            {
                                measurer.AddStored(days, reads, read);
                            }
                        }

                        if(cutOnServer)
                        {
                            if(!cutWarm || (!cutBlocksWarm && reads != null))
                            {
                                measurer.AddFiltered(days, files, reads, count: false);
                                cutWarm = true;
                                cutBlocksWarm |= reads != null;
                            }

                            measurer.AddFiltered(days, files, reads);
                        }

                        progress.Report(Invariant($"{group.Dataset} {group.Schema} {shape.Name}, {sent + 1:N0} of {shape.Responses.Count:N0} responses"));
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    TransportResult measured = measurer.Result(group.Dataset, group.Schema, shape.Name);
                    result.Transport.Add(measured);
                    TransportEncodingResult baseline = measured.Encodings.First(encoding => encoding.Encoding == Invariant($"zstd {DbnBlock.CompressionLevel}"));
                    TransportEncodingResult blocks = measured.Encodings.First(encoding => encoding.Encoding == Invariant($"DbnBlock {DbnBlockEncodingChoice.WordTransformShuffleZstd}"));
                    Console.WriteLine(Invariant($"  {group.Dataset} {group.Schema} {shape.Name,-5}: {measured.Responses:N0} responses, {measured.RecordBytes / 1e6:N1} MB of records; ")
                        + Invariant($"blocks {100.0 * blocks.Bytes / Math.Max(1, baseline.Bytes):N1}% of zstd 3, encode {blocks.EncodeMs:N0} ms against {baseline.EncodeMs:N0}, ")
                        + Invariant($"decode {blocks.DecodeMs:N0} ms against {baseline.DecodeMs:N0}, in all"));
                }
            }

            result.Resources = sampler.Stop();
            result.Save(settings.ResultsFolder);
            Console.WriteLine(Invariant($"Transport done in {result.Resources.ElapsedSeconds:N0} s"));
        }

        private static async Task<byte[][]> ReadDayFilesAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken)
        {
            byte[][] files = new byte[paths.Count][];
            for(int day = 0; day < paths.Count; ++day)
            {
                files[day] = await File.ReadAllBytesAsync(paths[day], cancellationToken).ConfigureAwait(false);
            }

            return files;
        }

        private static async Task<StoredRead[]> ReadStoredAsync(StoredBlocks stored, IReadOnlyList<TransportDay> days, CancellationToken cancellationToken)
        {
            StoredRead[] reads = new StoredRead[days.Count];
            for(int day = 0; day < days.Count; ++day)
            {
                reads[day] = await stored.ReadAsync(days[day], cancellationToken).ConfigureAwait(false);
            }

            return reads;
        }
    }
}
