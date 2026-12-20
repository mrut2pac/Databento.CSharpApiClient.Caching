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
    /// and times each read; an order-book schema's symbol-day is read an hour at a time through the client's stream, at random and in runs of consecutive hours. Every field of every
    /// record read is checked against the records the generator makes for it, or on a real cache against its imported day file, so a fast wrong answer cannot pass.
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
        /// Runs the query passes on a cache: on generated data, one set of passes over every quote instrument and one for each order-book instrument; on a real cache, one set for each
        /// dataset and schema it holds, as a second's data reads far slower than a minute's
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
            foreach(QuerySet set in real == null ? SyntheticSets(settings, market) : real.Groups.Select((group, index) => RealSet(settings, real, group, index)))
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

                        // the check reads every expected record again, so it runs as a pass of its own, outside the timing; an order book's hour is checked one at a time, as it holds
                        // the hour read, the day file's slices that cover it and the hour cut from them at once, a few GB of a front-month day's busiest hour
                        int checkReaders = set.Schema != null && RecordSchema.Get(set.Schema).IsOrderBook ? 1 : readers;
                        (_, long passMismatches) = await RunPassAsync(client, queries, checkReaders, set.ExpectedAsync, cancellationToken).ConfigureAwait(false);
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
                throw new InvalidDataException(Invariant($"{mismatches} reads did not return the records expected of them{first}."));
            }
        }

        /// <summary>
        /// The passes over generated data: every quote instrument together, picked as the synthetic market lists its contracts, then each order-book instrument's hours on their own
        /// </summary>
        private static IEnumerable<QuerySet> SyntheticSets(BenchmarkSettings settings, SyntheticMarket market)
        {
            List<InstrumentSettings> quotes = settings.Instruments.Where(instrument => !instrument.IsOrderBook).ToList();
            if(quotes.Count > 0)
            {
                yield return SyntheticQuoteSet(settings, market, quotes);
            }

            int index = 0;
            foreach(InstrumentSettings instrument in settings.Instruments.Where(instrument => instrument.IsOrderBook))
            {
                yield return SyntheticOrderBookSet(settings, market, instrument, ++index);
            }
        }

        /// <summary>
        /// The passes over the generated quote instruments together, picked as the synthetic market lists their contracts
        /// </summary>
        private static QuerySet SyntheticQuoteSet(BenchmarkSettings settings, SyntheticMarket market, List<InstrumentSettings> instruments)
        {
            return new QuerySet
            {
                Pick = (readers, order) =>
                {
                    int seed = settings.Seed + (readers * 7919) + (order == "random" ? 0 : 1);
                    List<(SyntheticContract Contract, DateTime Day)> picked = order == "random"
                        ? PickRandom(instruments, market, settings.RandomQueries, seed)
                        : PickSequential(instruments, market, settings.SequentialQueries, seed);
                    return picked.Select(
                        pick => new Query(
                            new SymbolDay(SyntheticMarket.GetDataset(pick.Contract.Instrument), SyntheticMarket.GetSchema(pick.Contract.Instrument), pick.Contract.Symbol, pick.Day),
                            pick.Contract,
                            null))
                        .ToList();
                },
                ExpectedAsync = (query, _) => Task.FromResult(Array.ConvertAll(market.CreateRecords(query.Contract, query.SymbolDay.Day), record => (IRecord)record)),
            };
        }

        /// <summary>
        /// The passes over one generated order-book instrument: hours of its contract-days, checked against the generated day cut to the hour
        /// </summary>
        private static QuerySet SyntheticOrderBookSet(BenchmarkSettings settings, SyntheticMarket market, InstrumentSettings instrument, int setIndex)
        {
            string dataset = SyntheticMarket.GetDataset(instrument);
            string schemaName = SyntheticMarket.GetSchema(instrument);
            RecordSchema schema = RecordSchema.Get(schemaName);
            Dictionary<SymbolDay, SyntheticContract> contracts = new();
            foreach(DateTime day in market.TradingDays)
            {
                foreach(SyntheticContract contract in market.ListContracts(instrument, day))
                {
                    contracts.Add(new SymbolDay(dataset, schemaName, contract.Symbol, day), contract);
                }
            }

            SymbolDay[] symbolDays = contracts.Keys.ToArray();
            return new QuerySet
            {
                Dataset = dataset,
                Schema = schemaName,
                Pick = (readers, order) => PickHours(settings, symbolDays, readers, order, setIndex).Select(hour => new Query(hour.SymbolDay, contracts[hour.SymbolDay], hour)).ToList(),
                ExpectedAsync = (query, _) => Task.FromResult(schema.InHour(market.CreateRecords(query.Contract, query.SymbolDay.Day).Cast<IRecord>(), query.Hour)),
            };
        }

        /// <summary>
        /// Picks the hours of a pass of an order-book schema, with seeds of its own for each set, so two sets of as many symbol-days are not read at the same positions
        /// </summary>
        private static List<SymbolHour> PickHours(BenchmarkSettings settings, IReadOnlyList<SymbolDay> symbolDays, int readers, string order, int setIndex)
        {
            int seed = settings.Seed + (readers * 7919) + (order == "random" ? 0 : 1) + (setIndex * 104729);
            return order == "random"
                ? HourPicks.PickRandom(symbolDays, settings.OrderBookQueries, seed)
                : HourPicks.PickSequential(symbolDays, settings.OrderBookQueries, seed);
        }

        /// <summary>
        /// The passes over one dataset and schema of a real cache, picked from its imported symbol-days and checked against their day files
        /// </summary>
        private static QuerySet RealSet(BenchmarkSettings settings, RealCache real, SchemaGroup group, int groupIndex)
        {
            if(RecordSchema.Get(group.Schema).IsOrderBook)
            {
                return new QuerySet
                {
                    Dataset = group.Dataset,
                    Schema = group.Schema,
                    Pick = (readers, order) => PickHours(settings, group.SymbolDays, readers, order, groupIndex).Select(hour => new Query(hour.SymbolDay, null, hour)).ToList(),
                    ExpectedAsync = (query, ct) => real.ReadExpectedHourAsync(query.Hour, ct),
                };
            }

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
                    return picked.Select(symbolDay => new Query(symbolDay, null, null)).ToList();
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
                IRecord[] read;
                long started = Stopwatch.GetTimestamp();
                if(query.Hour != null)
                {
                    // a timed stream counts its records and keeps none, so the pass holds what the stream holds; the check keeps them
                    StreamedRead streamed = await schema.StreamCachedAsync(client, query.Hour, expected != null, ct).ConfigureAwait(false);
                    latencies[index] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    Interlocked.Add(ref records, streamed.Count);
                    read = streamed.Records;
                }
                else
                {
                    Task reading = schema.StartReadCached(client, query.SymbolDay, ct);
                    await reading.ConfigureAwait(false);
                    latencies[index] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    read = schema.RecordsOf(reading);
                    Interlocked.Add(ref records, read.Length);
                }

                if(expected != null)
                {
                    string mismatch = ReadCheck.Compare(read, await expected(query, ct).ConfigureAwait(false), schema, query.SymbolDay);
                    if(mismatch != null && query.Hour != null)
                    {
                        mismatch = Invariant($"the {query.Hour.StartUtc:HH}:00 UTC hour of {mismatch}");
                    }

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

        private static List<(SyntheticContract Contract, DateTime Day)> PickRandom(List<InstrumentSettings> instruments, SyntheticMarket market, int count, int seed)
        {
            Random random = new(seed);
            List<(SyntheticContract Contract, DateTime Day)> queries = new(count);
            while(queries.Count < count)
            {
                (InstrumentSettings instrument, DateTime day) = PickInstrumentDay(instruments, market, random);
                IReadOnlyList<SyntheticContract> contracts = ListSomeContracts(market, instrument, day);
                queries.Add((contracts[random.Next(contracts.Count)], day));
            }

            return queries;
        }

        private static List<(SyntheticContract Contract, DateTime Day)> PickSequential(List<InstrumentSettings> instruments, SyntheticMarket market, int count, int seed)
        {
            Random random = new(seed);
            List<(SyntheticContract Contract, DateTime Day)> queries = new(count);
            while(queries.Count < count)
            {
                (InstrumentSettings instrument, DateTime day) = PickInstrumentDay(instruments, market, random);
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
        private static (InstrumentSettings Instrument, DateTime Day) PickInstrumentDay(List<InstrumentSettings> instruments, SyntheticMarket market, Random random)
        {
            DateTime day = market.TradingDays[random.Next(market.TradingDays.Count)];
            int pick = random.Next(instruments.Sum(instrument => instrument.ContractsPerDay));
            foreach(InstrumentSettings instrument in instruments)
            {
                if(pick < instrument.ContractsPerDay)
                {
                    return (instrument, day);
                }

                pick -= instrument.ContractsPerDay;
            }

            return (instruments[^1], day);
        }

        /// <summary>
        /// A symbol-day to read, with the generated contract it is of on generated data, and the hour of it to stream for an order-book schema, else <c>null</c> for the whole day
        /// </summary>
        private sealed record Query(SymbolDay SymbolDay, SyntheticContract Contract, SymbolHour Hour);

        /// <summary>
        /// One set of query passes: what it reads and what each read must return
        /// </summary>
        private sealed class QuerySet
        {
            /// <summary>
            /// Gets the dataset every query of the set reads, or <c>null</c> for generated quotes, which mix them.
            /// </summary>
            public string Dataset { get; init; }

            /// <summary>
            /// Gets the schema every query of the set reads, or <c>null</c> for generated quotes, which mix them.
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
