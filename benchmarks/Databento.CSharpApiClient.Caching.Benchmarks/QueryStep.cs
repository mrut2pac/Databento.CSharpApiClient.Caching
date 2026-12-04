using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.DataModel;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// Reads whole symbol-days through the cached client in <see cref="CacheMode.CacheOnly"/>, as a caller asks for a contract's day, in random order and in runs of neighboring contracts,
    /// and times each read. Every field of every record read is checked against the records the generator makes for it, or on a real cache against its imported day file,
    /// so a fast wrong answer cannot pass.
    /// </summary>
    internal static class QueryStep
    {
        /// <summary>
        /// The longest run of consecutive contracts a sequential pass reads, a batch download's worth
        /// </summary>
        private const int SequentialRunLength = 200;

        /// <summary>
        /// The first mismatch a check found, for the step's output, or <c>null</c>
        /// </summary>
        private static string firstMismatch;

        /// <summary>
        /// Runs the query passes on a cache: on generated data, one set of passes over every instrument; on a real cache, one set for each dataset and schema it holds,
        /// as a second's data reads far slower than a minute's
        /// </summary>
        /// <param name="settings">The run's settings</param>
        /// <param name="market">The generated data, or <c>null</c> on a real cache</param>
        /// <param name="real">The imported reference of a real cache, or <c>null</c> on generated data</param>
        /// <param name="cacheRoot">The cache read</param>
        /// <param name="label">What the cache is, which names the step: <c>dayfiles</c>, <c>archive</c>, <c>restored</c> or <c>unpacked</c></param>
        /// <param name="cancellationToken">Cancellation token</param>
        public static async Task RunAsync(BenchmarkSettings settings, SyntheticMarket market, RealCache real, string cacheRoot, string label, CancellationToken cancellationToken)
        {
            Console.WriteLine(Invariant($"Querying {cacheRoot} ({label})"));
            using ResourceSampler sampler = new();
            StepResult result = new()
            {
                Name = "query-" + label,
                PackageVersion = PackageVersion(),
            };

            // recorded as the step ran, so a report written later names the budget its reads had
            result.Values["ArchiveMemoryBudgetMiB"] = settings.ArchiveMemoryBudgetMiB ?? (CachedDatabentoClientOptions.DefaultArchiveIndexMemoryBudget / (1024 * 1024));
            if(real != null)
            {
                // the reference listing stays in memory through every pass, so the heap each pass keeps counts it too
                GC.Collect();
                GC.WaitForPendingFinalizers();
                result.Values["HeapBeforeReadsMB"] = GC.GetTotalMemory(forceFullCollection: true) / 1024.0 / 1024.0;
            }

            long mismatches = 0;
            foreach(QuerySet set in real == null ? new[] { SyntheticSet(settings, market) } : real.Groups.Select((group, index) => RealSet(settings, real, group, index)))
            {
                foreach(int readers in settings.QueryParallelism)
                {
                    foreach(string order in new[] { "random", "sequential" })
                    {
                        List<Query> queries = set.Pick(readers, order);
                        using CachedDatabentoClient client = OpenClient(cacheRoot, settings.ArchiveMemoryBudgetMiB);
                        foreach(bool repeat in new[] { false, true })
                        {
                            (QueryPassResult pass, _) = await RunPassAsync(client, queries, readers, null, cancellationToken).ConfigureAwait(false);
                            pass.Dataset = set.Dataset;
                            pass.Schema = set.Schema;
                            pass.Order = order;
                            pass.Repeat = repeat;
                            result.Queries.Add(pass);
                            Console.WriteLine(Invariant($"  {(set.Schema == null ? string.Empty : set.Schema + " ")}{order,-10} readers {readers,2} {(repeat ? "repeat" : "first "),-6}: ")
                                + Invariant($"mean {pass.MeanMs,7:N2} ms, p50 {pass.P50Ms,7:N2}, p95 {pass.P95Ms,7:N2}, p99 {pass.P99Ms,7:N2}, {pass.QueriesPerSecond,8:N0} reads/s,")
                                + Invariant($" {pass.RecordsPerSecond / 1e6,6:N2} M records/s, {pass.AllocatedBytesPerRead / 1024,6:N0} KB allocated a read, {pass.RetainedHeapMB,5:N0} MB heap kept,")
                                + Invariant($" GCs {pass.Gen0Collections}/{pass.Gen1Collections}/{pass.Gen2Collections} paused {pass.GcPauseMs,6:N1} ms,")
                                + Invariant($" peak {pass.PeakWorkingSetMB,5:N0} MB working set, {pass.PeakPrivateMemoryMB,5:N0} MB committed"));
                        }

                        // the check reads every expected record again, so it runs as a pass of its own, outside the timing
                        (_, long passMismatches) = await RunPassAsync(client, queries, readers, set.ExpectedAsync, cancellationToken).ConfigureAwait(false);
                        mismatches += passMismatches;
                    }
                }
            }

            result.Resources = sampler.Stop();
            result.Values["Mismatches"] = mismatches;
            string checkedAgainst = real == null ? "the generated records" : "the imported day files";
            string first = firstMismatch == null ? string.Empty : "; the first: " + firstMismatch;
            Console.WriteLine(Invariant($"  every read checked against {checkedAgainst}: {mismatches} mismatched{first}"));
            result.Save(settings.ResultsFolder);
            if(mismatches > 0)
            {
                throw new InvalidDataException(Invariant($"{mismatches} reads did not return the records expected of them."));
            }
        }

        /// <summary>
        /// The passes over generated data: every instrument together, picked as the synthetic market lists its contracts
        /// </summary>
        private static QuerySet SyntheticSet(BenchmarkSettings settings, SyntheticMarket market)
        {
            return new QuerySet
            {
                Pick = (readers, order) =>
                {
                    int seed = settings.Seed + (readers * 7919) + (order == "random" ? 0 : 1);
                    List<(SyntheticContract Contract, DateTime Day)> picked = order == "random"
                        ? PickRandom(settings, market, settings.RandomQueries, seed)
                        : PickSequential(settings, market, settings.SequentialQueries, seed);
                    return picked.Select(
                        pick => new Query(
                            new SymbolDay(SyntheticMarket.GetDataset(pick.Contract.Instrument), SyntheticMarket.GetSchema(pick.Contract.Instrument), pick.Contract.Symbol, pick.Day),
                            pick.Contract))
                        .ToList();
                },
                ExpectedAsync = (query, _) => Task.FromResult(Array.ConvertAll(market.CreateRecords(query.Contract, query.SymbolDay.Day), record => (IRecord)record)),
            };
        }

        /// <summary>
        /// The passes over one dataset and schema of a real cache, picked from its imported symbol-days and checked against their day files
        /// </summary>
        private static QuerySet RealSet(BenchmarkSettings settings, RealCache real, SchemaGroup group, int groupIndex)
        {
            return new QuerySet
            {
                Dataset = group.Dataset,
                Schema = group.Schema,
                Pick = (readers, order) =>
                {
                    // seeds of their own for each schema, so two schemas of as many symbol-days are not read at the same positions
                    int seed = settings.Seed + (readers * 7919) + (order == "random" ? 0 : 1) + (groupIndex * 104729);
                    List<SymbolDay> picked = order == "random"
                        ? RealCache.PickRandom(group.SymbolDays, settings.RandomQueries, seed)
                        : RealCache.PickSequential(group.SymbolDays, settings.SequentialQueries, seed);
                    return picked.Select(symbolDay => new Query(symbolDay, null)).ToList();
                },
                ExpectedAsync = (query, ct) => real.ReadExpectedAsync(query.SymbolDay, ct),
            };
        }

        /// <summary>
        /// Opens the cache offline: it never reaches Databento, so it needs no API key
        /// </summary>
        private static CachedDatabentoClient OpenClient(string cacheRoot, int? archiveMemoryBudgetMiB)
        {
            return new CachedDatabentoClient(new CachedDatabentoClientOptions
            {
                CacheRoot = cacheRoot,
                Role = CacheRole.Offline,
                ArchiveIndexMemoryBudget = archiveMemoryBudgetMiB.HasValue ? archiveMemoryBudgetMiB.Value * 1024L * 1024L : CachedDatabentoClientOptions.DefaultArchiveIndexMemoryBudget,
            });
        }

        /// <summary>
        /// Reads every query once with the readers given and times each read; with <paramref name="expected"/>, checks each read against it instead, its time not counted
        /// </summary>
        private static async Task<(QueryPassResult Pass, long Mismatches)> RunPassAsync(
            CachedDatabentoClient client,
            List<Query> queries,
            int readers,
            Func<Query, CancellationToken, Task<IRecord[]>> expected,
            CancellationToken cancellationToken)
        {
            double[] latencies = new double[queries.Count];
            long records = 0;
            long mismatches = 0;
            long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
            int[] collectionsBefore = [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)];
            TimeSpan pausedBefore = GC.GetTotalPauseDuration();
            using ResourceSampler sampler = new();
            Stopwatch wall = Stopwatch.StartNew();
            ParallelOptions options = new() { MaxDegreeOfParallelism = readers, CancellationToken = cancellationToken };
            await Parallel.ForEachAsync(Enumerable.Range(0, queries.Count), options, async (index, ct) =>
            {
                Query query = queries[index];
                RecordSchema schema = RecordSchema.Get(query.SymbolDay.Schema);
                long started = Stopwatch.GetTimestamp();
                Task reading = schema.StartReadCached(client, query.SymbolDay, ct);
                await reading.ConfigureAwait(false);
                latencies[index] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                IRecord[] read = schema.RecordsOf(reading);
                Interlocked.Add(ref records, read.Length);
                if(expected != null)
                {
                    string mismatch = ReadCheck.Compare(read, await expected(query, ct).ConfigureAwait(false), schema, query.SymbolDay);
                    if(mismatch != null)
                    {
                        Interlocked.CompareExchange(ref firstMismatch, mismatch, null);
                        Interlocked.Increment(ref mismatches);
                    }
                }
            }).ConfigureAwait(false);
            wall.Stop();
            double allocatedPerRead = (GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore) / (double)queries.Count;

            // read before the full collections below, so they count only what the reads caused
            double pausedMs = (GC.GetTotalPauseDuration() - pausedBefore).TotalMilliseconds;
            // a collection of a generation counts in every younger one too, so each generation keeps only the collections that went no further
            int[] reached = [GC.CollectionCount(0) - collectionsBefore[0], GC.CollectionCount(1) - collectionsBefore[1], GC.CollectionCount(2) - collectionsBefore[2]];
            int[] collections = [reached[0] - reached[1], reached[1] - reached[2], reached[2]];
            ResourceUse use = sampler.Stop();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            double retainedHeapMB = GC.GetTotalMemory(forceFullCollection: true) / 1024.0 / 1024.0;

            Array.Sort(latencies);
            QueryPassResult pass = new()
            {
                Readers = readers,
                Queries = queries.Count,
                Records = records,
                MeanMs = latencies.Average(),
                P50Ms = Percentile(latencies, 0.50),
                P95Ms = Percentile(latencies, 0.95),
                P99Ms = Percentile(latencies, 0.99),
                QueriesPerSecond = queries.Count / wall.Elapsed.TotalSeconds,
                RecordsPerSecond = records / wall.Elapsed.TotalSeconds,
                AllocatedBytesPerRead = allocatedPerRead,
                Gen0Collections = collections[0],
                Gen1Collections = collections[1],
                Gen2Collections = collections[2],
                GcPauseMs = pausedMs,
                RetainedHeapMB = retainedHeapMB,
                PeakPrivateMemoryMB = use.PeakPrivateMemoryMB,
                PeakWorkingSetMB = use.PeakWorkingSetMB,
            };
            return (pass, mismatches);
        }

        /// <summary>
        /// Gets the package's informational version, with the commit it was built from
        /// </summary>
        internal static string PackageVersion()
        {
            return typeof(CachedDatabentoClient).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? typeof(CachedDatabentoClient).Assembly.GetName().Version.ToString(3);
        }

        private static double Percentile(double[] sorted, double fraction)
        {
            return sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(fraction * sorted.Length) - 1)];
        }

        private static List<(SyntheticContract Contract, DateTime Day)> PickRandom(BenchmarkSettings settings, SyntheticMarket market, int count, int seed)
        {
            Random random = new(seed);
            List<(SyntheticContract Contract, DateTime Day)> queries = new(count);
            while(queries.Count < count)
            {
                (InstrumentSettings instrument, DateTime day) = PickInstrumentDay(settings, market, random);
                IReadOnlyList<SyntheticContract> contracts = ListSomeContracts(market, instrument, day);
                queries.Add((contracts[random.Next(contracts.Count)], day));
            }

            return queries;
        }

        private static List<(SyntheticContract Contract, DateTime Day)> PickSequential(BenchmarkSettings settings, SyntheticMarket market, int count, int seed)
        {
            Random random = new(seed);
            List<(SyntheticContract Contract, DateTime Day)> queries = new(count);
            while(queries.Count < count)
            {
                (InstrumentSettings instrument, DateTime day) = PickInstrumentDay(settings, market, random);
                IReadOnlyList<SyntheticContract> contracts = ListSomeContracts(market, instrument, day);
                int first = random.Next(contracts.Count);
                int length = Math.Min(Math.Min(SequentialRunLength, count - queries.Count), contracts.Count - first);
                queries.AddRange(contracts.Skip(first).Take(length).Select(contract => (contract, day)));
            }

            return queries;
        }

        /// <summary>
        /// Lists the contracts of an instrument's day, which a query can only pick from if there is one
        /// </summary>
        /// <exception cref="InvalidDataException">The instrument lists no contract that day: every strike is zero or below</exception>
        private static IReadOnlyList<SyntheticContract> ListSomeContracts(SyntheticMarket market, InstrumentSettings instrument, DateTime day)
        {
            IReadOnlyList<SyntheticContract> contracts = market.ListContracts(instrument, day);
            if(contracts.Count == 0)
            {
                throw new InvalidDataException(Invariant($"{instrument.Root} lists no contract on {day:yyyy-MM-dd}: every strike is zero or below. ")
                    + "Raise its Price or lower StrikeStep or StrikesPerSide.");
            }

            return contracts;
        }

        /// <summary>
        /// Picks a trading day and an instrument, weighted by the contracts each lists, so every symbol-day is as likely as any other
        /// </summary>
        private static (InstrumentSettings Instrument, DateTime Day) PickInstrumentDay(BenchmarkSettings settings, SyntheticMarket market, Random random)
        {
            DateTime day = market.TradingDays[random.Next(market.TradingDays.Count)];
            int pick = random.Next(settings.Instruments.Sum(instrument => instrument.ContractsPerDay));
            foreach(InstrumentSettings instrument in settings.Instruments)
            {
                if(pick < instrument.ContractsPerDay)
                {
                    return (instrument, day);
                }

                pick -= instrument.ContractsPerDay;
            }

            return (settings.Instruments[^1], day);
        }

        /// <summary>
        /// A symbol-day to read, with the generated contract it is of on generated data
        /// </summary>
        private sealed record Query(SymbolDay SymbolDay, SyntheticContract Contract);

        /// <summary>
        /// One set of query passes: what it reads and what each read must return
        /// </summary>
        private sealed class QuerySet
        {
            /// <summary>
            /// Gets the dataset every query of the set reads, or <c>null</c> for generated data, which mixes them.
            /// </summary>
            public string Dataset { get; init; }

            /// <summary>
            /// Gets the schema every query of the set reads, or <c>null</c> for generated data, which mixes them.
            /// </summary>
            public string Schema { get; init; }

            /// <summary>
            /// Gets what picks the queries of a pass from its readers and its order, <c>random</c> or <c>sequential</c>.
            /// </summary>
            public Func<int, string, List<Query>> Pick { get; init; }

            /// <summary>
            /// Gets what reads the records a query must return.
            /// </summary>
            public Func<Query, CancellationToken, Task<IRecord[]>> ExpectedAsync { get; init; }
        }
    }
}
