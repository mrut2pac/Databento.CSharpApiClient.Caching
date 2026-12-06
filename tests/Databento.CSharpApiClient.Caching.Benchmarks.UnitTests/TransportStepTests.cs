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

            Assert.IsTrue(saved.Transport.All(result => result.Encodings[^1].Encoding == TransportMeasurer.Stored && result.Encodings[^1].Bytes > 0), "every shape sends its stored blocks");
            Assert.IsTrue(saved.Transport.Single(result => result.Schema == "cbbo-1m" && result.Shape == "hour").Encodings[^1].ExcessRecordBytes > 0, "an hour of a day block sends the day");
            Assert.AreEqual(0, saved.Transport.Single(result => result.Schema == "cbbo-1m" && result.Shape == "day").Encodings[^1].ExcessRecordBytes);
            StringAssert.Contains(report, "| DbnBlock stored |");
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
