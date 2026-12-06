using System;
using System.Collections.Generic;
using System.Diagnostics;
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

            for(int index = 0; index < reference.Groups.Count; ++index)
            {
                SchemaGroup group = reference.Groups[index];
                RecordSchema schema = RecordSchema.Get(group.Schema);
                using StoredBlocks stored = await StoredBlocks.OpenAsync(settings.CacheRoot, group.Dataset, group.Schema, cancellationToken).ConfigureAwait(false);
                if(stored.IsEmpty && index == 0)
                {
                    Console.WriteLine("  No DbnPack file in the cache, so no stored blocks are sent; compact it to DbnPack first to send them");
                }

                foreach(TransportShape shape in TransportResponses.Pick(group, settings.TransportResponses, settings.Seed + index))
                {
                    using TransportMeasurer measurer = new(settings.TransportLevels, DbnPackArchive.GetWordTransforms(group.Schema));
                    for(int sent = 0; sent < shape.Responses.Count; ++sent)
                    {
                        IReadOnlyList<SymbolDay> response = shape.Responses[sent];
                        TransportDay[] days = new TransportDay[response.Count];
                        for(int day = 0; day < days.Length; ++day)
                        {
                            string path = reference.PathOf(response[day]);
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
                        if(!stored.IsEmpty)
                        {
                            StoredRead[] warmUp = sent == 0 ? await ReadStoredAsync(stored, days, cancellationToken).ConfigureAwait(false) : null;
                            if(warmUp != null && !warmUp.Contains(null))
                            {
                                measurer.AddStored(days, warmUp, 0, count: false);
                            }

                            long start = Stopwatch.GetTimestamp();
                            StoredRead[] reads = await ReadStoredAsync(stored, days, cancellationToken).ConfigureAwait(false);
                            long read = Stopwatch.GetTimestamp() - start;
                            if(reads.Contains(null))
                            {
                                measurer.SkipStored();
                            }
                            else
                            {
                                measurer.AddStored(days, reads, read);
                            }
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
