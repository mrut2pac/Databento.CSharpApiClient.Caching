using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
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
            Assert.IsFalse(report.Contains("UTC hour", StringComparison.Ordinal), "with no order-book pass the report says nothing of hours");
            AssertTablesAreSquare(report);
        }

        [TestMethod]
        public void Write_SyntheticDataWithAnOrderBookInstrument_GivesEveryRowItsSchema_AndSaysAnOrderBookReadIsAnHour()
        {
            using TestCache source = new();
            BenchmarkSettings settings = Settings(source, real: false);
            StepResult dayFiles = Queries((null, null), ("GLBX.MDP3", "mbo"));
            dayFiles.Name = "query-dayfiles";
            Dictionary<string, StepResult> results = new() { ["query-dayfiles"] = dayFiles, ["query-archive"] = Queries((null, null), ("GLBX.MDP3", "mbo")) };

            string report = ReportWriter.Write(settings, new SyntheticMarket(settings), results);

            StringAssert.Contains(report, "| Cache | Schema | Order | Readers | Mean |");
            StringAssert.Contains(report, "| day files | quotes | random | 1 |");
            StringAssert.Contains(report, "| archive | GLBX.MDP3 mbo | random | 1 | first |");
            StringAssert.Contains(report, "an mbo read is one UTC hour of a symbol-day through `StreamMboAsync`");
            AssertTablesAreSquare(report);
        }

        [TestMethod]
        public void Write_RealCacheWithMbo_SaysAnOrderBookReadIsAnHour()
        {
            using TestCache source = new();
            Dictionary<string, StepResult> results = new() { ["query-archive"] = Queries(("GLBX.MDP3", "bbo-1m"), ("GLBX.MDP3", "mbo")) };

            string report = ReportWriter.Write(Settings(source, real: true), null, results);

            StringAssert.Contains(report, "| archive | GLBX.MDP3 mbo | sequential | 8 | first |");
            StringAssert.Contains(report, "an mbo read is one UTC hour of a symbol-day through `StreamMboAsync`");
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

        [TestMethod]
        public void Write_TransportStep_GivesEachShapeATableOfItsEncodings_AndOfDelivery_PerResponse()
        {
            using TestCache source = new();
            StepResult step = new() { Name = "transport", Transport = new List<TransportResult> { Transported("day", ("zstd 3", 13_080_000, 240, 126), ("DbnBlock Smallest", 8_420_000, 180, 128)) } };

            string report = ReportWriter.Write(Settings(source, real: true), null, new Dictionary<string, StepResult> { ["transport"] = step });

            StringAssert.Contains(report, "## Sending responses");
            StringAssert.Contains(report, "OPRA.PILLAR cbbo-1m, one symbol, one day: 2,000 responses sampled, of 33.2 KB of records each on average. DbnBlock encodes a block a day.");
            StringAssert.Contains(report, "| Encoding | Bytes | Of zstd 3 | Encode | Decode | Send at 100 Mb/s | Send at 1 Gb/s |");
            StringAssert.Contains(
                report,
                "Combined delivery - server encode + send over wire + client decode:\n\n| Encoding | At 100 Mb/s | At 1 Gb/s |".ReplaceLineEndings());
            Assert.IsFalse(report.Contains("| Model | Bytes |", StringComparison.Ordinal), "no model sent what is stored");
            StringAssert.Contains(report, "*No figure includes reading the records from disk, which every row needs and the query steps measure");
            StringAssert.Contains(report, "A real request also adds its protocol's: a connection, a TLS handshake, HTTP headers");
            StringAssert.Contains(report, "bury the saving on a small response such as one symbol's 1-minute day");

            // a response's mean: 13,080,000 bytes, 240 ms and 126 ms over 2,000 responses, and its 6,540 bytes over the link
            StringAssert.Contains(report, "| zstd 3 | 6.54 KB | 100% | 0.120 ms | 0.063 ms | 0.523 ms | 0.052 ms |");
            StringAssert.Contains(report, "| zstd 3 | 0.706 ms | 0.235 ms |");
            StringAssert.Contains(report, "| DbnBlock Smallest | 4.21 KB | 64.4% | 0.090 ms | 0.064 ms | 0.337 ms | 0.034 ms |");
            StringAssert.Contains(report, "| DbnBlock Smallest | 0.491 ms | 0.188 ms |");
            AssertTablesAreSquare(report);
        }

        [TestMethod]
        public void Write_TransportTimesOfEveryMagnitude_KeepThreeFiguresOrTheWholeMilliseconds()
        {
            using TestCache source = new();
            TransportResult chain = Transported(
                "chain",
                ("zstd 3", 491_620_000, 8_798, 2_670),
                ("zstd 19", 354_800_000, 1_449_022, 2_336),
                ("DbnBlock ZstdOnly", 1_000, 999.7, 9_999.6),
                ("zstd 9", 1_000, 99_960, 1));
            chain.Responses = 1000;
            StepResult step = new() { Name = "transport", Transport = new List<TransportResult> { chain } };

            string report = ReportWriter.Write(Settings(source, real: true), null, new Dictionary<string, StepResult> { ["transport"] = step });

            StringAssert.Contains(report, "| zstd 3 | 492 KB | 100% | 8.80 ms | 2.67 ms | 39.3 ms | 3.93 ms |");
            StringAssert.Contains(report, "| zstd 3 | 50.8 ms | 15.4 ms |");
            StringAssert.Contains(report, "| zstd 19 | 355 KB | 72.2% | 1,449 ms | 2.34 ms | 28.4 ms | 2.84 ms |");
            StringAssert.Contains(report, "| zstd 19 | 1,480 ms | 1,454 ms |");

            StringAssert.Contains(report, "| zstd 9 | 0.001 KB | 0.0% | 100 ms | 0.001 ms | 0.000 ms | 0.000 ms |", "99.96 ms rounds to whole milliseconds");
            StringAssert.Contains(report, "| zstd 9 | 100 ms | 100 ms |");

            // 0.9997 ms and 9.9996 ms round up into the next number of decimals, not to 1.000 and 10.00
            Assert.AreEqual("1.00 ms | 10.0 ms", Regex.Match(report, @"\| DbnBlock ZstdOnly \| [^|]+\| [^|]+\| ([^|]+\| [^|]+)\|").Groups[1].Value.Trim());
        }

        [TestMethod]
        public void Write_TransportStoredBlocksThatSkippedResponses_AverageOverTheResponsesTheySent()
        {
            using TestCache source = new();
            TransportResult hour = Transported("hour", ("zstd 3", 1_000_000, 20, 6), ("DbnBlock stored", 3_000_000, 40, 30));
            hour.Encodings[1].Blocks = 1_000;
            hour.Encodings[1].SkippedResponses = 1_000;
            hour.Encodings[1].KeptRecordBytes = 10_000_000;
            hour.Encodings[1].ExcessRecordBytes = 30_000_000;
            StepResult step = new() { Name = "transport", Transport = new List<TransportResult> { hour } };

            string report = ReportWriter.Write(Settings(source, real: true), null, new Dictionary<string, StepResult> { ["transport"] = step });

            // zstd 3 over all 2,000 responses, the stored blocks over the 1,000 they sent, and the share of the two means; the records dropped a share of what the sent ones decoded
            StringAssert.Contains(report, "| zstd 3 | 0.500 KB | 100% | 0.010 ms | 0.003 ms | 0.040 ms | 0.004 ms |");
            StringAssert.Contains(report, "| zstd 3 | 0.053 ms | 0.017 ms |");
            StringAssert.Contains(report, "| DbnBlock stored | 3.00 KB | 600.0% | 0 ms | 0.030 ms | 0.270 ms | 0.054 ms | 75.0% |");
            Assert.IsFalse(report.Contains("| DbnBlock stored | 0.270 ms |", StringComparison.Ordinal), "the stored blocks are in the table of what is stored alone");
            StringAssert.Contains(report, "*DbnBlock stored*: the server's read took 0.040 ms a response");
            StringAssert.Contains(report, "*DbnBlock stored* left out 1,000 responses, a symbol-day of each in no DbnPack file of the cache, so its figures are of the others");
            AssertTablesAreSquare(report);
        }

        [TestMethod]
        public void Write_TransportSentAsStored_GivesEachModelsServerWork_AndHowEachIsPriced()
        {
            using TestCache source = new();
            TransportResult hour = Transported(
                "hour",
                ("zstd 3", 1_000_000, 20, 6),
                ("DbnBlock stored", 2_000_000, 40, 30),
                ("zstd day files stored", 4_000_000, 60, 50),
                ("zstd day files filtered", 1_000_000, 100, 6),
                ("DbnBlock filtered", 800_000, 80, 8));
            hour.Encodings[1].KeptRecordBytes = 10_000_000;
            hour.Encodings[1].ExcessRecordBytes = 30_000_000;
            hour.Encodings[1].PricedRecords = 500_000;
            hour.Encodings[1].PricedUnpackedBytes = 40_000_000;
            hour.Encodings[1].PricedResponses = 2_000;
            hour.Encodings[2].KeptRecordBytes = 10_000_000;
            hour.Encodings[2].ExcessRecordBytes = 30_000_000;
            hour.Encodings[2].PricedUnpackedBytes = 30_000_000;
            hour.Encodings[2].PricedResponses = 1_500;
            hour.Encodings[2].UnpricedUnits = 500;
            StepResult step = new() { Name = "transport", Transport = new List<TransportResult> { hour } };

            string report = ReportWriter.Write(Settings(source, real: true), null, new Dictionary<string, StepResult> { ["transport"] = step });

            // over 2,000 responses: what is stored has no server work, what is cut has its decode, cut and encode
            StringAssert.Contains(report, "| Model | Bytes | Of zstd 3 | Server | Client decode | Delivered at 100 Mb/s | Delivered at 1 Gb/s | Records dropped |");
            StringAssert.Contains(report, "| DbnBlock stored | 1.00 KB | 200.0% | 0 ms | 0.015 ms | 0.095 ms | 0.023 ms | 75.0% |");
            StringAssert.Contains(report, "| zstd day files stored | 2.00 KB | 400.0% | 0 ms | 0.025 ms | 0.185 ms | 0.041 ms | 75.0% |");
            StringAssert.Contains(report, "| zstd day files filtered | 0.500 KB | 100.0% | 0.050 ms | 0.003 ms | 0.093 ms | 0.057 ms | 0% |");
            StringAssert.Contains(report, "| DbnBlock filtered | 0.400 KB | 80.0% | 0.040 ms | 0.004 ms | 0.076 ms | 0.047 ms | 0% |");
            StringAssert.Contains(report, "*DbnBlock stored* is priced from the DbnPack index without decoding, at 250 records, 20.0 KB unpacked, a response");
            StringAssert.Contains(report, "A day file is sent whole, its DBN header and metadata included, which every other row leaves out");
            StringAssert.Contains(report, "*Server* is that decode, cut and encode");

            // the day files are priced over the responses whose every file states its size
            StringAssert.Contains(
                report,
                "*zstd day files stored* is priced without decoding from the DBN size each file's zstd frame states, header included, "
                    + "20.0 KB a response over the 1,500 responses whose files all state it");
            Assert.IsFalse(report.Contains("No DbnPack file was in the run's cache", StringComparison.Ordinal));
            StringAssert.Contains(report, "500 files, written by 1.9 or earlier, state no size and could not be priced so.");
            AssertTablesAreSquare(report);
        }

        [TestMethod]
        public void Write_TransportShapeWithNoResponse_SaysNoneWasSampled()
        {
            using TestCache source = new();
            TransportResult chain = Transported("chain", ("zstd 3", 0, 0, 0));
            chain.Responses = 0;
            StepResult step = new() { Name = "transport", Transport = new List<TransportResult> { chain } };

            string report = ReportWriter.Write(Settings(source, real: true), null, new Dictionary<string, StepResult> { ["transport"] = step });

            StringAssert.Contains(report, "OPRA.PILLAR cbbo-1m, a whole options chain, one day: no response sampled. DbnBlock encodes a block per contract.");
            AssertTablesAreSquare(report);
        }

        [TestMethod]
        public void Write_TransportStoredBlocksThatSentNothing_GiveNoFigures()
        {
            using TestCache source = new();
            TransportResult hour = Transported("hour", ("zstd 3", 1_000_000, 20, 6), ("DbnBlock stored", 0, 0, 0));
            hour.Encodings[1].SkippedResponses = 2_000;
            StepResult step = new() { Name = "transport", Transport = new List<TransportResult> { hour } };

            string report = ReportWriter.Write(Settings(source, real: true), null, new Dictionary<string, StepResult> { ["transport"] = step });

            StringAssert.Contains(report, "| DbnBlock stored | \u2014 | \u2014 | \u2014 | \u2014 | \u2014 | \u2014 | \u2014 |");
            StringAssert.Contains(report, "*DbnBlock stored* left out 2,000 responses");
            AssertTablesAreSquare(report);
        }

        [TestMethod]
        public void Write_TransportBlocksOfSmallest_SaysHowManyWereKeptInPlainZstd()
        {
            using TestCache source = new();
            TransportResult day = Transported("day", ("zstd 3", 13_070_000, 238, 126), ("DbnBlock Smallest", 8_430_000, 179, 128), ("DbnBlock ZstdOnly", 12_900_000, 120, 90));
            day.Encodings[1].Blocks = 2_000;
            day.Encodings[1].ZstdBlocks = 37;
            day.Encodings[2].Blocks = 2_000;
            day.Encodings[2].ZstdBlocks = 2_000;
            StepResult step = new() { Name = "transport", Transport = new List<TransportResult> { day } };

            string report = ReportWriter.Write(Settings(source, real: true), null, new Dictionary<string, StepResult> { ["transport"] = step });

            StringAssert.Contains(report, "Under Smallest, 37 of 2,000 blocks (1.9%) were kept in plain zstd.");
            AssertTablesAreSquare(report);
        }

        [TestMethod]
        public void Write_TransportStoredBlocks_SaysTheyAreReadAndHowMuchTheClientDropped()
        {
            using TestCache source = new();
            TransportResult hour = Transported("hour", ("zstd 3", 1_000_000, 20, 5), ("DbnBlock stored", 3_000_000, 40, 30));
            hour.Encodings[1].Blocks = 1_000;
            hour.Encodings[1].ExcessRecordBytes = 3L * hour.RecordBytes;
            StepResult step = new() { Name = "transport", Transport = new List<TransportResult> { hour } };

            string report = ReportWriter.Write(Settings(source, real: true), null, new Dictionary<string, StepResult> { ["transport"] = step });

            // a result written before the kept bytes were counted: every response's records were kept
            StringAssert.Contains(report, "| 0 ms | 0.015 ms |");
            StringAssert.Contains(report, "| 75.0% |");
            StringAssert.Contains(report, "*DbnBlock stored*: the server's read took 0.020 ms a response");
            AssertTablesAreSquare(report);
        }

        [TestMethod]
        public void Write_TransportChain_GivesItsRangeOfContracts_AndABlockPerContract()
        {
            using TestCache source = new();
            TransportResult chain = Transported("chain", ("zstd 3", 35_900_000, 687, 577));
            chain.Responses = 8;
            chain.MinSymbolDays = 642;
            chain.MaxSymbolDays = 2333;
            StepResult step = new() { Name = "transport", Transport = new List<TransportResult> { chain } };

            string report = ReportWriter.Write(Settings(source, real: true), null, new Dictionary<string, StepResult> { ["transport"] = step });

            StringAssert.Contains(
                report,
                "a whole options chain, one day: 8 responses sampled, of 642 to 2,333 contracts and 8.30 MB of records each on average. DbnBlock encodes a block per contract.");
        }

        [TestMethod]
        public void Write_TransportOfOneSecondData_SaysItsBlocksAreFifteenMinutesEach()
        {
            using TestCache source = new();
            TransportResult day = Transported("day", ("zstd 3", 1_000, 1, 1));
            day.Schema = "cbbo-1s";
            StepResult step = new() { Name = "transport", Transport = new List<TransportResult> { day } };

            string report = ReportWriter.Write(Settings(source, real: true), null, new Dictionary<string, StepResult> { ["transport"] = step });

            StringAssert.Contains(report, "DbnBlock encodes a block each 15 minutes.");
        }

        [TestMethod]
        public void Write_TransportOfAnHourOfOneMinuteData_SaysTheHourIsOneBlock()
        {
            using TestCache source = new();
            StepResult step = new() { Name = "transport", Transport = new List<TransportResult> { Transported("hour", ("zstd 3", 1_000, 1, 1)) } };

            string report = ReportWriter.Write(Settings(source, real: true), null, new Dictionary<string, StepResult> { ["transport"] = step });

            StringAssert.Contains(report, "DbnBlock encodes the hour as one block.");
        }

        [TestMethod]
        public void Write_TransportHour_NamesItsShape()
        {
            using TestCache source = new();
            StepResult step = new() { Name = "transport", Transport = new List<TransportResult> { Transported("hour", ("zstd 3", 1_000, 1, 1)) } };

            string report = ReportWriter.Write(Settings(source, real: true), null, new Dictionary<string, StepResult> { ["transport"] = step });

            StringAssert.Contains(report, "OPRA.PILLAR cbbo-1m, one symbol, one hour: 2,000 responses sampled,");
        }

        [TestMethod]
        public void Write_NoTransportStep_HasNoSendingSection()
        {
            using TestCache source = new();

            string report = ReportWriter.Write(Settings(source, real: true), null, new Dictionary<string, StepResult>());

            Assert.IsFalse(report.Contains("## Sending responses", StringComparison.Ordinal));
        }

        private static TransportResult Transported(string shape, params (string Encoding, long Bytes, double EncodeMs, double DecodeMs)[] encodings)
        {
            return new TransportResult
            {
                Dataset = "OPRA.PILLAR",
                Schema = "cbbo-1m",
                Shape = shape,
                Responses = 2000,
                Records = 828_750,
                RecordBytes = 66_400_000,
                Encodings = encodings.Select(encoding => new TransportEncodingResult
                    {
                        Encoding = encoding.Encoding,
                        Bytes = encoding.Bytes,
                        EncodeMs = encoding.EncodeMs,
                        DecodeMs = encoding.DecodeMs,
                    })
                    .ToList(),
            };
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
