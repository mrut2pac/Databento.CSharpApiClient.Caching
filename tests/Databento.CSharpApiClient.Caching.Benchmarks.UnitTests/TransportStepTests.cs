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
    public sealed class TransportStepTests
    {
        private static readonly DateTime Day = new(2025, 3, 3, 0, 0, 0, DateTimeKind.Utc);

        [TestMethod]
        public async Task RunAsync_ImportedCache_SavesEachSchemasShapes_AndTheReportGivesThemTables()
        {
            using TestCache source = new();
            source.WriteCbbo("SPXW  250306C05000000", Day, records: 30);
            source.WriteCbbo("SPXW  250306P05000000", Day, records: 30);
            source.WriteCbbo("SPXW  250306C05000000", Day.AddDays(1), records: 30);
            source.WriteBbo("MESH5", Day, records: 30);
            BenchmarkSettings settings = Settings(source);
            await ImportStep.RunAsync(settings, CancellationToken.None);

            await TransportStep.RunAsync(settings, RealCache.List(settings.ReferenceRoot), CancellationToken.None);
            StepResult saved = StepResult.ReadAll(settings.ResultsFolder)["transport"];
            string report = ReportWriter.Write(settings, null, new Dictionary<string, StepResult> { ["transport"] = saved });

            CollectionAssert.AreEqual(
                new[]
                {
                    "GLBX.MDP3 bbo-1m hour", "GLBX.MDP3 bbo-1m day", "GLBX.MDP3 bbo-1m month",
                    "OPRA.PILLAR cbbo-1m hour", "OPRA.PILLAR cbbo-1m day", "OPRA.PILLAR cbbo-1m month", "OPRA.PILLAR cbbo-1m chain",
                },
                saved.Transport.Select(result => Invariant($"{result.Dataset} {result.Schema} {result.Shape}")).ToArray());
            TransportResult chain = saved.Transport.Single(result => result.Shape == "chain");
            Assert.AreEqual(2, chain.Responses);
            Assert.AreEqual(1, chain.MinSymbolDays);
            Assert.AreEqual(2, chain.MaxSymbolDays);
            Assert.AreEqual(90, chain.Records);
            StringAssert.Contains(report, "OPRA.PILLAR cbbo-1m, a whole options chain, one day: 2 responses sampled, of 1 to 2 contracts and");
            Assert.AreEqual(7, report.Split('\n').Count(line => line.StartsWith("| Encoding | Bytes |", StringComparison.Ordinal)));
            Assert.AreEqual(7, report.Split('\n').Count(line => line.StartsWith("| Encoding | At 100 Mb/s |", StringComparison.Ordinal)), "each shape's delivered table");

            // no DbnPack file: the day files are sent as stored, and cut for an hour of a 1-minute schema, the report saying why no stored blocks were
            Assert.IsTrue(saved.Transport.All(result => Model(result, TransportMeasurer.StoredDayFiles).Bytes > 0));
            Assert.IsFalse(saved.Transport.SelectMany(result => result.Encodings)
                .Any(encoding => encoding.Encoding == TransportMeasurer.Stored || encoding.Encoding == TransportMeasurer.FilteredBlocks));
            Assert.IsTrue(Model(saved.Transport.Single(result => result.Schema == "cbbo-1m" && result.Shape == "hour"), TransportMeasurer.FilteredDayFiles).Bytes > 0);
            StringAssert.Contains(report, "No DbnPack file was in the run's cache, so no stored blocks were sent");
        }

        [TestMethod]
        public async Task RunAsync_CacheCompactedToDbnPack_SendsEachShapesStoredBlocks_AndTheReportSaysWhatWasDropped()
        {
            using TestCache source = new();
            source.WriteCbbo("SPXW  250306C05000000", Day, records: 120);
            source.WriteCbbo("SPXW  250306P05000000", Day, records: 120);
            source.WriteCbbo1Sec("SPXW  250306C05000000", Day, records: 240, TimeSpan.FromMinutes(1));
            BenchmarkSettings settings = Settings(source);
            settings.ArchiveFormat = Caching.ArchiveFormat.DbnPack;
            await ImportStep.RunAsync(settings, CancellationToken.None);
            await MaintenanceSteps.CompactAsync(settings, "compact", Caching.CompactionMode.Auto, CancellationToken.None);

            await TransportStep.RunAsync(settings, RealCache.List(settings.ReferenceRoot), CancellationToken.None);
            StepResult saved = StepResult.ReadAll(settings.ResultsFolder)["transport"];
            string report = ReportWriter.Write(settings, null, new Dictionary<string, StepResult> { ["transport"] = saved });

            Assert.IsTrue(saved.Transport.All(result => Model(result, TransportMeasurer.Stored).Bytes > 0), "every shape sends its stored blocks");
            Assert.IsTrue(saved.Transport.All(result => Model(result, TransportMeasurer.StoredDayFiles).Bytes > 0), "and its day files");
            Assert.IsTrue(saved.Transport.All(result => Model(result, TransportMeasurer.Stored).PricedUnpackedBytes > 0), "priced from the index");
            Assert.IsTrue(saved.Transport.All(result => Model(result, TransportMeasurer.StoredDayFiles).PricedUnpackedBytes > 0), "priced from the frames' stated sizes");
            TransportResult hour = saved.Transport.Single(result => result.Schema == "cbbo-1m" && result.Shape == "hour");
            Assert.IsTrue(Model(hour, TransportMeasurer.Stored).ExcessRecordBytes > 0, "an hour of a day block sends the day");
            Assert.IsTrue(Model(hour, TransportMeasurer.StoredDayFiles).ExcessRecordBytes > 0, "an hour of a day file sends the day");
            Assert.IsTrue(Model(hour, TransportMeasurer.FilteredDayFiles).Bytes > 0 && Model(hour, TransportMeasurer.FilteredBlocks).Bytes > 0, "an hour is also cut on the server");
            Assert.AreEqual(0, Model(saved.Transport.Single(result => result.Schema == "cbbo-1m" && result.Shape == "day"), TransportMeasurer.Stored).ExcessRecordBytes);
            Assert.IsFalse(
                saved.Transport.Where(result => result.Shape != "hour").SelectMany(result => result.Encodings).Any(encoding => encoding.Encoding == TransportMeasurer.FilteredBlocks),
                "only an hour is cut");
            StringAssert.Contains(report, "| DbnBlock stored |");
            StringAssert.Contains(report, "| zstd day files filtered |");
        }

        [TestMethod]
        public async Task RunAsync_CacheWithMbo_SendsItsOtherSchemasAndLeavesTheOrderBookOut()
        {
            using TestCache source = new();
            source.WriteBbo("MESH5", Day, records: 30);
            source.WriteMbo("ESH5", Day, 30, TimeSpan.FromMinutes(1));
            BenchmarkSettings settings = Settings(source);
            await ImportStep.RunAsync(settings, CancellationToken.None);

            await TransportStep.RunAsync(settings, RealCache.List(settings.ReferenceRoot), CancellationToken.None);

            // a response of an order-book day is several GB: the step measures responses of the other schemas only
            CollectionAssert.AreEqual(new[] { "bbo-1m" }, StepResult.ReadAll(settings.ResultsFolder)["transport"].Transport.Select(result => result.Schema).Distinct().ToArray());
        }

        private static TransportEncodingResult Model(TransportResult result, string model)
        {
            return result.Encodings.Single(encoding => encoding.Encoding == model);
        }

        /// <summary>
        /// Gets settings of a run on the test cache, five responses a shape at levels 3 and 9
        /// </summary>
        internal static BenchmarkSettings Settings(TestCache source)
        {
            string path = Path.Combine(source.Folder, "settings.json");
            string work = Path.Combine(source.Folder, "work").Replace("\\", "\\\\", StringComparison.Ordinal);
            string root = source.Root.Replace("\\", "\\\\", StringComparison.Ordinal);
            File.WriteAllText(path, Invariant($$"""{ "WorkFolder": "{{work}}", "SourceCache": "{{root}}", "TransportResponses": 5, "TransportLevels": [ 3, 9 ] }"""));
            BenchmarkSettings settings = BenchmarkSettings.Read(path);
            settings.RunName = "test";
            return settings;
        }
    }
}
