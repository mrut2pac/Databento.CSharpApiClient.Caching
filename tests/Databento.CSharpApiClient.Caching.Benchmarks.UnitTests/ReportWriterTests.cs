using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.DataModel;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.Benchmarks.UnitTests
{
    [TestClass]
    public sealed class ReportWriterTests
    {
        private static readonly DateTime Day = new(2026, 10, 16, 0, 0, 0, DateTimeKind.Utc);

        [TestMethod]
        public async Task Write_RealCache_DescribesTheSchemasItsImportListedAndGivesEveryQueryRowItsSchema()
        {
            using TestCache source = new();
            source.WriteCbbo("SPXW  261016C06600000", Day);
            source.WriteBbo("MESZ6", Day);
            BenchmarkSettings settings = Settings(source, real: true);
            await ImportStep.RunAsync(settings, CancellationToken.None);
            Dictionary<string, StepResult> results = StepResult.ReadAll(settings.ResultsFolder);
            results["query-archive"] = Queries(("GLBX.MDP3", "bbo-1m"), ("OPRA.PILLAR", "cbbo-1m"));

            // a later import changes the reference; the report still describes the data this run read
            Directory.Delete(settings.ReferenceRoot, recursive: true);
            string report = ReportWriter.Write(settings, null, results);

            StringAssert.Contains(report, "2 symbol-days on 1 days");
            StringAssert.Contains(report, "| GLBX.MDP3 | bbo-1m | 1 | 1 | 2026-10-16 | 2026-10-16 |");
            StringAssert.Contains(report, "| OPRA.PILLAR | cbbo-1m | 1 | 1 | 2026-10-16 | 2026-10-16 |");
            StringAssert.Contains(report, "| archive | GLBX.MDP3 bbo-1m | random |");
            AssertTablesAreSquare(report);
            Assert.IsFalse(report.Contains("synthetic", StringComparison.Ordinal), "a real cache's report calls nothing synthetic");
        }

        [TestMethod]
        public void Write_TwoDatasetsOfOneSchema_NotesEachDatasetsArchiveReadsOnItsOwn()
        {
            using TestCache source = new();
            source.WriteBbo("MESZ6", Day);
            Dictionary<string, StepResult> results = new() { ["query-archive"] = Queries(("GLBX.MDP3", "bbo-1m"), ("XNAS.ITCH", "bbo-1m")) };

            string report = ReportWriter.Write(Settings(source, real: true), null, results);

            StringAssert.Contains(report, "- Random reads of GLBX.MDP3 bbo-1m over the archive");
            StringAssert.Contains(report, "- Random reads of XNAS.ITCH bbo-1m over the archive");
        }

        [TestMethod]
        public void Write_SyntheticData_HasNoSchemaColumn()
        {
            using TestCache source = new();
            BenchmarkSettings settings = Settings(source, real: false);
            Dictionary<string, StepResult> results = new() { ["query-archive"] = Queries((null, null)) };

            string report = ReportWriter.Write(settings, new SyntheticMarket(settings), results);

            StringAssert.Contains(report, "| Cache | Order | Readers | Pass | Mean |");
            StringAssert.Contains(report, "| archive | random | 1 | first |");
            StringAssert.Contains(report, "- Random reads over the archive took");
            AssertTablesAreSquare(report);
        }

        [TestMethod]
        public void Write_PassWithCollections_ShowsItsCountsAndPause_AndAnOlderRunsPassShowsThemNotMeasured()
        {
            using TestCache source = new();
            StepResult step = Queries(("GLBX.MDP3", "bbo-1m"));
            step.Queries[0].Gen0Collections = 12;
            step.Queries[0].Gen1Collections = 3;
            step.Queries[0].Gen2Collections = 0;
            step.Queries[0].GcPauseMs = 45.24;

            string report = ReportWriter.Write(Settings(source, real: true), null, new Dictionary<string, StepResult> { ["query-archive"] = step });

            StringAssert.Contains(report, "| 0 KB | 12 / 3 / 0 | 45.2 ms | 0 MB |");
            StringAssert.Contains(report, "| 0 KB | \u2014 | \u2014 | 0 MB |");
            StringAssert.Contains(report, "is a value the run behind this report did not measure");
            AssertTablesAreSquare(report);
        }

        [TestMethod]
        public void Write_CompactStep_NamesTheFormatItRecorded()
        {
            using TestCache source = new();

            string report = ReportWriter.Write(Settings(source, real: true), null, new Dictionary<string, StepResult> { ["compact"] = Archived("compact", ArchiveFormat.DbnPack, DateTime.UtcNow) });

            StringAssert.Contains(report, "DbnPack files");
        }

        [TestMethod]
        [DataRow(ArchiveFormat.Parquet, true)]
        [DataRow(ArchiveFormat.DbnPack, true)]
        [DataRow(ArchiveFormat.DbnPack, false)]
        public void Write_CompactStep_StatesTheArchiveFormatInTheHeaderAfterThePackage(ArchiveFormat format, bool real)
        {
            using TestCache source = new();
            BenchmarkSettings settings = Settings(source, real);
            Dictionary<string, StepResult> results = new() { ["compact"] = Archived("compact", format, DateTime.UtcNow), ["query-archive"] = Queries(real ? ("GLBX.MDP3", "bbo-1m") : (null, null)) };

            string report = ReportWriter.Write(settings, real ? null : new SyntheticMarket(settings), results);

            int at = report.IndexOf(Invariant($"Archive format: {format}, as the compact step wrote it."), StringComparison.Ordinal);
            int package = report.IndexOf("Package: ", StringComparison.Ordinal);
            int summary = report.IndexOf("## Summary", StringComparison.Ordinal);
            Assert.IsTrue(at >= 0 && package >= 0 && summary >= 0, report);
            Assert.IsTrue(at > package, "the format follows the package line");
            Assert.IsTrue(at < summary, "the format is in the header, before the summary");
        }

        [TestMethod]
        public void Write_RebuildAfterCompact_StatesTheFormatTheRebuildWrote()
        {
            using TestCache source = new();
            DateTime compacted = new(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc);
            Dictionary<string, StepResult> results = new()
            {
                ["compact"] = Archived("compact", ArchiveFormat.Parquet, compacted),
                ["rebuild"] = Archived("rebuild", ArchiveFormat.DbnPack, compacted.AddMinutes(5)),
            };

            string report = ReportWriter.Write(Settings(source, real: true), null, results);

            StringAssert.Contains(report, "Archive format: DbnPack, as the rebuild step wrote it.");
            Assert.IsFalse(report.Contains("Archive format: Parquet", StringComparison.Ordinal), "the compact step's format was converted by the rebuild after it");
        }

        [TestMethod]
        public void Write_NoCompactStep_StatesNoArchiveFormat()
        {
            using TestCache source = new();
            Dictionary<string, StepResult> results = new() { ["query-dayfiles"] = Queries(("GLBX.MDP3", "bbo-1m")) };

            string report = ReportWriter.Write(Settings(source, real: true), null, results);

            Assert.IsFalse(report.Contains("Archive format:", StringComparison.Ordinal), "a run that compacted nothing has no archive to name");
        }

        [TestMethod]
        public void Write_RealCache_SaysWhatTheReportHoldsAndThatItHoldsNoRecords()
        {
            using TestCache source = new();

            string report = ReportWriter.Write(Settings(source, real: true), null, new Dictionary<string, StepResult>());

            StringAssert.Contains(report, "this report holds the run's timings and counts and the cache's datasets, schemas and date ranges, none of its records.");
            Assert.IsFalse(report.Contains("stays with them", StringComparison.Ordinal), "the report no longer tells its owner to keep it");
        }

        /// <summary>
        /// A compact or rebuild step's results, recording the format it wrote and when it finished
        /// </summary>
        private static StepResult Archived(string name, ArchiveFormat format, DateTime finishedUtc)
        {
            StepResult step = new() { Name = name, FinishedUtc = finishedUtc, Resources = new ResourceUse() };
            foreach(string key in new[] { "DayFilesAbsorbed", "FullFilesWritten", "GroupsCompacted", "BytesBefore", "BytesAfter", "DayFilesPerSecond", "RowsPerSecond" })
            {
                step.Values[key] = 1;
            }

            step.Values["ArchiveFormat"] = (int)format;
            return step;
        }

        /// <summary>
        /// Asserts every row of every table has as many cells as its header
        /// </summary>
        private static void AssertTablesAreSquare(string report)
        {
            int header = 0;
            foreach(string line in report.Split('\n').Select(line => line.TrimEnd('\r')))
            {
                if(!line.StartsWith('|'))
                {
                    header = 0;
                    continue;
                }

                int cells = line.Count(character => character == '|');
                if(header == 0)
                {
                    header = cells;
                }

                Assert.AreEqual(header, cells, line);
            }
        }

        /// <summary>
        /// A query step's results: for each dataset and schema, random reads far slower than sequential ones, with 1 and 8 readers
        /// </summary>
        private static StepResult Queries(params (string Dataset, string Schema)[] sets)
        {
            StepResult step = new() { Name = "query-archive" };
            foreach((string dataset, string schema) in sets)
            {
                foreach(int readers in new[] { 1, 8 })
                {
                    foreach(string order in new[] { "random", "sequential" })
                    {
                        step.Queries.Add(new QueryPassResult
                        {
                            Dataset = dataset,
                            Schema = schema,
                            Order = order,
                            Readers = readers,
                            Queries = 10,
                            MeanMs = order == "random" ? 10 : 1,
                            QueriesPerSecond = 100,
                        });
                    }
                }
            }

            return step;
        }

        private static BenchmarkSettings Settings(TestCache source, bool real)
        {
            string path = Path.Combine(source.Folder, "settings.json");
            string work = Path.Combine(source.Folder, "work").Replace("\\", "\\\\", StringComparison.Ordinal);
            string root = source.Root.Replace("\\", "\\\\", StringComparison.Ordinal);
            File.WriteAllText(path, real
                ? Invariant($$"""{ "WorkFolder": "{{work}}", "SourceCache": "{{root}}" }""")
                : Invariant($$"""{ "WorkFolder": "{{work}}", "StartDate": "2026-10-12", "EndDate": "2026-10-16", "Instruments": [ { "Root": "SPY", "Kind": "Option" } ] }"""));
            BenchmarkSettings settings = BenchmarkSettings.Read(path);
            settings.RunName = "test";
            return settings;
        }
    }
}
