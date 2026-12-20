// Ignore Spelling: Mbo

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.Benchmarks.UnitTests
{
    [TestClass]
    public sealed class QueryStepTests
    {
        private static readonly DateTime Day = new(2026, 10, 16, 0, 0, 0, DateTimeKind.Utc);

        [TestMethod]
        [DataRow(ArchiveFormat.DbnPack)]
        [DataRow(ArchiveFormat.Parquet)]
        public async Task RunAsync_SyntheticOrderBookInstrument_ReadsHoursOfItsDbnDayFilesAndOfTheArchive_EveryOneChecked(ArchiveFormat format)
        {
            using TestCache folder = new();
            BenchmarkSettings settings = Settings(
                folder,
                Invariant($$"""
                    "StartDate": "2026-10-14", "EndDate": "2026-10-16", "RandomQueries": 20, "SequentialQueries": 20, "OrderBookQueries": 30, "ArchiveFormat": "{{format}}",
                    "Instruments": [
                      { "Root": "SPY", "Kind": "Option", "Price": 500, "StrikesPerSide": 1, "RecordsPerDay": 5 },
                      { "Root": "ES", "Kind": "FutureMbo", "Price": 6000, "RecordsPerDay": 2400, "FirstMinuteUtc": 0 } ]
                    """));
            SyntheticMarket market = new(settings);

            await SeedStep.RunAsync(settings, market, CancellationToken.None);
            Assert.AreEqual(3, Directory.GetFiles(Path.Combine(settings.CacheRoot, "GLBX.MDP3", "mbo"), "*.dbnday", SearchOption.AllDirectories).Length, "a day file a trading day");
            await QueryStep.RunAsync(settings, market, null, settings.CacheRoot, "dayfiles", CancellationToken.None);
            await MaintenanceSteps.CompactAsync(settings, "compact", CompactionMode.Auto, CancellationToken.None);
            await QueryStep.RunAsync(settings, market, null, settings.CacheRoot, "archive", CancellationToken.None);

            Dictionary<string, StepResult> results = StepResult.ReadAll(settings.ResultsFolder);
            foreach(string step in new[] { "query-dayfiles", "query-archive" })
            {
                StepResult queried = results[step];
                Assert.AreEqual(0, queried.Values["Mismatches"]);
                QueryPassResult[] orderBook = queried.Queries.Where(pass => pass.Schema == "mbo").ToArray();
                QueryPassResult[] quotes = queried.Queries.Where(pass => pass.Schema == null).ToArray();

                // two orders and two reader counts, a first pass and a repeat each
                Assert.AreEqual(8, orderBook.Length, step);
                Assert.AreEqual(8, quotes.Length, step);
                Assert.IsTrue(orderBook.All(pass => pass.Dataset == "GLBX.MDP3" && pass.Queries == 30), step);
                Assert.IsTrue(quotes.All(pass => pass.Queries == 20), step);

                // an hour holds 100 of the day's 2,400 records
                Assert.IsTrue(orderBook.All(pass => pass.Records == 30 * 100), string.Join(", ", orderBook.Select(pass => pass.Records)));
            }

            CollectionAssert.AreEqual(
                results["query-dayfiles"].Queries.Select(pass => pass.Records).ToArray(),
                results["query-archive"].Queries.Select(pass => pass.Records).ToArray(),
                "the archive passes read the same hours and contract-days");
        }

        [TestMethod]
        public async Task RunAsync_RealCacheWithMbo_ReadsHoursCheckedAgainstTheReferenceDay()
        {
            using TestCache source = new();
            source.WriteMbo("ESZ6", Day, 3000, TimeSpan.FromSeconds(10));
            source.WriteCbbo("SPXW  261016C06600000", Day);
            BenchmarkSettings settings = RealSettings(source);
            await ImportStep.RunAsync(settings, CancellationToken.None);

            await QueryStep.RunAsync(settings, null, RealCache.List(settings.ReferenceRoot), settings.CacheRoot, "dayfiles", CancellationToken.None);

            StepResult queried = StepResult.ReadAll(settings.ResultsFolder)["query-dayfiles"];
            Assert.AreEqual(0, queried.Values["Mismatches"]);
            QueryPassResult[] orderBook = queried.Queries.Where(pass => pass.Schema == "mbo").ToArray();
            Assert.AreEqual(8, orderBook.Length);
            Assert.IsTrue(orderBook.All(pass => pass.Queries == 50));

            // the day's records run from 13:30 to about 21:50, so some hours hold none, and an hour of them holds at most 360
            Assert.IsTrue(orderBook.All(pass => pass.Records > 0 && pass.Records <= 50 * 360), string.Join(", ", orderBook.Select(pass => pass.Records)));
            QueryPassResult[] cbbo = queried.Queries.Where(pass => pass.Schema == "cbbo-1m").ToArray();
            Assert.AreEqual(8, cbbo.Length);
            Assert.IsTrue(cbbo.All(pass => pass.Queries == 4));
        }

        [TestMethod]
        public async Task RunAsync_RealCacheWhoseMboDayDiffersFromTheReference_Throws()
        {
            using TestCache source = new();
            source.WriteMbo("ESZ6", Day, 3000, TimeSpan.FromSeconds(10));
            BenchmarkSettings settings = RealSettings(source);
            await ImportStep.RunAsync(settings, CancellationToken.None);
            RealCache cache = RealCache.List(settings.CacheRoot);
            await TestCache.ChangeFirstMboSizeAsync(cache.PathOf(cache.Groups[0].SymbolDays[0]), "ESZ6", Day);

            // a fast wrong answer cannot pass: the 13:00 hour, read in every sequential run that starts before it, holds the changed record
            InvalidDataException thrown = await Assert.ThrowsExceptionAsync<InvalidDataException>(
                () => QueryStep.RunAsync(settings, null, RealCache.List(settings.ReferenceRoot), settings.CacheRoot, "dayfiles", CancellationToken.None));
            StringAssert.Contains(thrown.Message, "the 13:00 UTC hour of");
            StringAssert.Contains(thrown.Message, "ESZ6");
        }

        private static BenchmarkSettings RealSettings(TestCache source)
        {
            string root = source.Root.Replace("\\", "\\\\", StringComparison.Ordinal);
            return Settings(source, Invariant($$""" "SourceCache": "{{root}}", "RandomQueries": 4, "SequentialQueries": 4, "OrderBookQueries": 50 """));
        }

        private static BenchmarkSettings Settings(TestCache folder, string members)
        {
            string path = Path.Combine(folder.Folder, "settings.json");
            string work = Path.Combine(folder.Folder, "work").Replace("\\", "\\\\", StringComparison.Ordinal);
            File.WriteAllText(path, Invariant($$"""{ "WorkFolder": "{{work}}", "Seed": 11, "Parallelism": 2, "MaxParallelGroups": 2, "QueryParallelism": [ 1, 2 ], {{members}} }"""));
            BenchmarkSettings settings = BenchmarkSettings.Read(path);
            settings.RunName = "test";
            return settings;
        }
    }
}
