// Ignore Spelling: Mbo dbnday

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.Caching.UnitTests.Archive;
using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZstdSharp;

using static Databento.CSharpApiClient.Caching.UnitTests.Client.CachedClientFixture;

namespace Databento.CSharpApiClient.Caching.UnitTests.Client
{
    /// <summary>
    /// Batch folders and batch jobs of mbo: each data file holds one symbol-day, or a part of one when split by size, and is streamed into its <c>.dbnday</c> file as it is read,
    /// so no file is held in memory whole. A folder not split by symbol and by day is refused, and so is a file found holding more than one symbol-day, with no part of a day left saved.
    /// </summary>
    [TestClass]
    public sealed class CachedDatabentoClientMboBatchTests
    {
        private const string Future = "ESZ6";

        private const string Other = "NQZ6";

        private static readonly DateTime First = Day.AddDays(-1);

        private CachedClientFixture fixture;

        [TestInitialize]
        public void TestInitialize()
        {
            this.fixture = new CachedClientFixture();
            this.fixture.Databento.List(Future, Other);
        }

        [TestCleanup]
        public void TestCleanup()
        {
            this.fixture.Dispose();
        }

        [TestMethod]
        public async Task IngestBatchFolderAsync_SplitBySymbolAndDay_StreamsEachFileIntoItsDbnDayFile()
        {
            string folder = this.WriteFolder(
                "split",
                new DataFile(Future, First, MboAt(Future, First, 1, 2)),
                new DataFile(Future, Day, MboAt(Future, Day, 3, 4, 5)),
                new DataFile(Other, First, MboAt(Other, First, 6)),
                new DataFile(Other, Day, MboAt(Other, Day, 7, 8)));
            FakeProgress<BatchProgress> progress = new();
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                BatchReport report = await client.IngestBatchFolderAsync(folder, progress);

                Assert.AreEqual(4, report.SymbolDaysSaved);
                Assert.AreEqual(0, report.SymbolDaysSavedEmpty + report.SymbolDaysAlreadyCached);
                CollectionAssert.AreEqual(Hours(First, 1, 2), ReceivedTimes(await this.ReadDayFileAsync(Future, First)));
                CollectionAssert.AreEqual(Hours(Day, 3, 4, 5), ReceivedTimes(await this.ReadDayFileAsync(Future, Day)));
                CollectionAssert.AreEqual(Hours(First, 6), ReceivedTimes(await this.ReadDayFileAsync(Other, First)));
                CollectionAssert.AreEqual(Hours(Day, 7, 8), ReceivedTimes(await this.ReadDayFileAsync(Other, Day)));
                Assert.IsTrue((await this.ReadDayFileAsync(Other, Day)).All(record => record.Symbol == Other));
                CollectionAssert.AreEqual(new[] { 0, 1, 2, 3, 4 }, progress.Reports.Select(told => told.FilesDone).ToArray(), "the start, then each file read");
            }
        }

        [TestMethod]
        public async Task IngestBatchFolderAsync_SplitBySize_StreamsTheParts_OfASymbolDay_IntoOneDayFile()
        {
            string folder = this.WriteFolder(
                "size",
                splitSize: true,
                files: new[]
                {
                    new DataFile(Future, First, MboAt(Future, First, 1, 2), "a"),
                    new DataFile(Future, First, MboAt(Future, First, 3), "b"),
                    new DataFile(Future, Day, MboAt(Future, Day, 4), "a"),
                    new DataFile(Future, Day, MboAt(Future, Day, 5, 6), "b"),
                    new DataFile(Other, First, MboAt(Other, First, 7), "a"),
                    new DataFile(Other, Day, MboAt(Other, Day, 8), "a"),
                });
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                BatchReport report = await client.IngestBatchFolderAsync(folder);

                Assert.AreEqual(4, report.SymbolDaysSaved);
                CollectionAssert.AreEqual(Hours(First, 1, 2, 3), ReceivedTimes(await this.ReadDayFileAsync(Future, First)));
                CollectionAssert.AreEqual(Hours(Day, 4, 5, 6), ReceivedTimes(await this.ReadDayFileAsync(Future, Day)));
            }
        }

        [TestMethod]
        public async Task IngestBatchFolderAsync_NotSplitBySymbolAndDay_IsRefused_AndSavesNothing()
        {
            DataFile[] files = { new(Future, First, MboAt(Future, First, 1)), new(Future, Day, MboAt(Future, Day, 2)) };
            string notBySymbol = this.WriteFolder("notBySymbol", splitSymbols: false, files: files);
            string byWeek = this.WriteFolder("byWeek", splitDuration: "\"week\"", files: files);
            string notByTime = this.WriteFolder("notByTime", splitDuration: "null", files: files);
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                foreach(string folder in new[] { notBySymbol, byWeek, notByTime })
                {
                    NotSupportedException refused = await Assert.ThrowsExceptionAsync<NotSupportedException>(() => client.IngestBatchFolderAsync(folder));

                    StringAssert.Contains(refused.Message, "EnsureCachedAsync");
                }

                Assert.AreEqual(0, this.CountMboFiles());
                Assert.AreEqual(0, this.fixture.Databento.SymbologyRequests.Count);
            }
        }

        [TestMethod]
        public async Task IngestBatchFolderAsync_FileHoldingASecondSymbolDay_IsRefused_AndLeavesNoPartOfEitherDay()
        {
            MboRecordDbn[] interleaved = MboAt(Future, Day, 3, 5).Concat(MboAt(Other, Day, 4)).OrderBy(record => record.TsReceivedUtc).ToArray();
            string folder = this.WriteFolder(
                "interleaved",
                new DataFile(Future, First, MboAt(Future, First, 1)),
                new DataFile(new[] { Future, Other }, Future, Day, interleaved));
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                await Assert.ThrowsExceptionAsync<NotSupportedException>(() => client.IngestBatchFolderAsync(folder));

                CollectionAssert.AreEqual(Hours(First, 1), ReceivedTimes(await this.ReadDayFileAsync(Future, First)));
                Assert.IsFalse(File.Exists(this.DayFilePath(Future, Day)));
                Assert.IsFalse(File.Exists(this.DayFilePath(Other, Day)));
                Assert.AreEqual(1, this.CountMboFiles());
            }
        }

        [TestMethod]
        public async Task IngestBatchFolderAsync_SymbolDaySeenAgainAfterAnother_IsRefused_AndItsPartSavedDropped()
        {
            string folder = this.WriteFolder(
                "again",
                splitSize: true,
                files: new[]
                {
                    new DataFile(Future, Day, MboAt(Future, Day, 1), "a"),
                    new DataFile(Other, Day, MboAt(Other, Day, 2), "b"),
                    new DataFile(new[] { Future }, "ZZZ", Day, MboAt(Future, Day, 3), "c"),
                });
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                await Assert.ThrowsExceptionAsync<NotSupportedException>(() => client.IngestBatchFolderAsync(folder));

                Assert.IsFalse(File.Exists(this.DayFilePath(Future, Day)), "the part of the day read before is not kept");
                CollectionAssert.AreEqual(Hours(Day, 2), ReceivedTimes(await this.ReadDayFileAsync(Other, Day)));
            }
        }

        [TestMethod]
        public async Task IngestBatchFolderAsync_FileReturningToASymbolDaySavedBefore_IsRefused_AndThatDayDropped()
        {
            MboRecordDbn[] otherThenFuture = MboAt(Other, Day, 2).Concat(MboAt(Future, Day, 3)).ToArray();
            string folder = this.WriteFolder(
                "returning",
                new DataFile(Future, Day, MboAt(Future, Day, 1)),
                new DataFile(new[] { Other, Future }, Other, Day, otherThenFuture));
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                await Assert.ThrowsExceptionAsync<NotSupportedException>(() => client.IngestBatchFolderAsync(folder));

                Assert.IsFalse(File.Exists(this.DayFilePath(Future, Day)));
                Assert.IsFalse(File.Exists(this.DayFilePath(Other, Day)));
            }
        }

        [TestMethod]
        public async Task IngestBatchFolderAsync_SymbolDayAlreadyCached_IsKept_AndTheNextOneStillSaved()
        {
            await this.SaveDayFileAsync(Future, First, MboAt(Future, First, 9));
            string folder = this.WriteFolder(
                "cached",
                new DataFile(Future, First, MboAt(Future, First, 1, 2)),
                new DataFile(Future, Day, MboAt(Future, Day, 3)));
            using(CachedDatabentoClient client = this.fixture.CreateClient(options => options.EmptyDayPolicy = EmptyDayPolicy.Never))
            {
                BatchReport report = await client.IngestBatchFolderAsync(folder);

                Assert.AreEqual(1, report.SymbolDaysSaved);
                Assert.AreEqual(1, report.SymbolDaysAlreadyCached);
                CollectionAssert.AreEqual(Hours(First, 9), ReceivedTimes(await this.ReadDayFileAsync(Future, First)));
                CollectionAssert.AreEqual(Hours(Day, 3), ReceivedTimes(await this.ReadDayFileAsync(Future, Day)));
            }
        }

        [TestMethod]
        public async Task IngestBatchFolderAsync_SymbolDayInTheMonthArchive_IsAlreadyCached_AndNoDayFileWritten()
        {
            await this.SaveDayFileAsync(Future, First, MboAt(Future, First, 9));
            ArchiveCompactorOptions compactorOptions = this.fixture.Cache.CreateOptions(new FakeTimeProvider(new DateTime(2026, 11, 19, 2, 0, 0, DateTimeKind.Utc)));
            compactorOptions.ArchiveFormat = ArchiveFormat.DbnPack;
            Assert.AreEqual(1L, (await new DatabentoArchiveCompactor(compactorOptions).CompactAsync()).DayFilesAbsorbed);
            string folder = this.WriteFolder("archived", new DataFile(Future, First, MboAt(Future, First, 1, 2)), new DataFile(Future, Day, MboAt(Future, Day, 3)));
            using(CachedDatabentoClient client = this.fixture.CreateClient(options => options.EmptyDayPolicy = EmptyDayPolicy.Never))
            {
                BatchReport report = await client.IngestBatchFolderAsync(folder);

                Assert.AreEqual(1, report.SymbolDaysSaved);
                Assert.AreEqual(1, report.SymbolDaysAlreadyCached);
                Assert.IsFalse(File.Exists(this.DayFilePath(Future, First)));
                CollectionAssert.AreEqual(Hours(Day, 3), ReceivedTimes(await this.ReadDayFileAsync(Future, Day)));
            }
        }

        [TestMethod]
        public async Task IngestBatchFolderAsync_SymbolDayWithoutRecords_IsSavedEmpty_AsTheEmptyDayPolicySays()
        {
            string folder = this.WriteFolder("empty", new DataFile(Future, First, MboAt(Future, First, 1)), new DataFile(Future, Day, MboAt(Future, Day, 2)));
            using(CachedDatabentoClient client = this.fixture.CreateClient(options => options.EmptyDayPolicy = EmptyDayPolicy.CacheAlways))
            {
                BatchReport report = await client.IngestBatchFolderAsync(folder);

                Assert.AreEqual(2, report.SymbolDaysSaved);
                Assert.AreEqual(2, report.SymbolDaysSavedEmpty);
                Assert.AreEqual(0, (await this.ReadDayFileAsync(Other, Day)).Length);
            }
        }

        [TestMethod]
        public async Task IngestBatchFolderAsync_DayNotFinal_IsLeftOut_AndItsFileNotSaved()
        {
            string folder = this.WriteFolder(
                "degraded",
                degradedDay: Day,
                files: new[] { new DataFile(Future, First, MboAt(Future, First, 1)), new DataFile(Future, Day, MboAt(Future, Day, 2)) });
            using(CachedDatabentoClient client = this.fixture.CreateClient(options => options.EmptyDayPolicy = EmptyDayPolicy.Never))
            {
                BatchReport report = await client.IngestBatchFolderAsync(folder);

                Assert.AreEqual(1, report.SymbolDaysSaved);
                CollectionAssert.AreEqual(new[] { Day }, report.DaysLeftOut.ToArray());
                Assert.IsFalse(File.Exists(this.DayFilePath(Future, Day)));
            }
        }

        [TestMethod]
        public async Task RunBatchJobAsync_Mbo_SubmitsAJobSplitBySymbolAndDay_AndStreamsItsFilesIntoDbnDayFiles()
        {
            this.fixture.Databento.JobSample = this.WriteFolder(
                "job",
                new DataFile(Future, First, MboAt(Future, First, 1)),
                new DataFile(Future, Day, MboAt(Future, Day, 2, 3)),
                new DataFile(Other, First, MboAt(Other, First, 4)),
                new DataFile(Other, Day, MboAt(Other, Day, 5)));
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                BatchReport report = await client.RunBatchJobAsync(Datasets.GlbxMdp3, Schema.Mbo, new[] { Future, Other }, new DateTimeOffset(First), DayEnd, 1m);

                FakeBatchJob job = this.fixture.Databento.Jobs.Single();
                Assert.AreEqual("mbo", job.Fields["schema"]);
                Assert.AreEqual("true", job.Fields["split_symbols"]);
                Assert.AreEqual("day", job.Fields["split_duration"]);
                Assert.AreEqual(4, report.SymbolDaysSaved);
                CollectionAssert.AreEqual(Hours(Day, 2, 3), ReceivedTimes(await this.ReadDayFileAsync(Future, Day)));
            }
        }

        [TestMethod]
        public async Task RunBatchJobAsync_Mbo_JobSubmittedBefore_IsReusedOnlyWhenSplitBySymbolAndDay()
        {
            this.fixture.Databento.JobSample = this.WriteFolder("reused", new DataFile(Future, First, MboAt(Future, First, 1)), new DataFile(Future, Day, MboAt(Future, Day, 2)));
            DateTime expires = this.fixture.Clock.GetUtcNow().UtcDateTime.AddDays(20);
            FakeBatchJob notBySymbol = this.EarlierMboJob("EARLIER-NOT-BY-SYMBOL", expires, splitSymbols: false, splitDuration: "day");
            FakeBatchJob byWeek = this.EarlierMboJob("EARLIER-BY-WEEK", expires, splitSymbols: true, splitDuration: "week");
            this.fixture.Databento.Jobs.AddRange(new[] { notBySymbol, byWeek });
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                BatchReport first = await client.RunBatchJobAsync(Datasets.GlbxMdp3, Schema.Mbo, new[] { Future }, new DateTimeOffset(First), DayEnd, 1m);

                Assert.AreEqual(0, first.ReusedJobIds.Count);
                Assert.AreEqual(1, first.JobIds.Count);
            }

            this.fixture.Databento.Jobs.Clear();
            this.fixture.Databento.Jobs.Add(this.EarlierMboJob("EARLIER-SPLIT", expires, splitSymbols: true, splitDuration: "day"));
            foreach(string path in Directory.GetFiles(this.fixture.Cache.Root, "*" + DbnDayFile.Extension, SearchOption.AllDirectories))
            {
                File.Delete(path);
            }

            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                BatchReport second = await client.RunBatchJobAsync(Datasets.GlbxMdp3, Schema.Mbo, new[] { Future }, new DateTimeOffset(First), DayEnd, 1m);

                CollectionAssert.AreEqual(new[] { "EARLIER-SPLIT" }, second.ReusedJobIds.ToArray());
                Assert.AreEqual(2, second.SymbolDaysSaved);
            }
        }

        /// <summary>
        /// Creates MBO records of a symbol received at hours of a day, each with its own values
        /// </summary>
        private static MboRecordDbn[] MboAt(string symbol, DateTime day, params double[] hours)
        {
            MboRecordDbn[] records = Enumerable.Range(1, hours.Length).Select(ArchiveTestRecords.CreateFullyPopulated<MboRecordDbn>).ToArray();
            for(int i = 0; i < records.Length; ++i)
            {
                records[i].Symbol = symbol;
                records[i].TsReceivedUtc = DateTime.SpecifyKind(day, DateTimeKind.Utc).AddHours(hours[i]);
            }

            return records;
        }

        private static DateTime[] Hours(DateTime day, params double[] hours)
        {
            return hours.Select(hour => DateTime.SpecifyKind(day, DateTimeKind.Utc).AddHours(hour)).ToArray();
        }

        private static DateTime[] ReceivedTimes(IEnumerable<IMboRecord> records)
        {
            return records.Select(record => record.TsReceivedUtc.Value).ToArray();
        }

        private static long ToNanoseconds(DateTime utc)
        {
            return (utc - DateTime.UnixEpoch).Ticks * 100;
        }

        private FakeBatchJob EarlierMboJob(string id, DateTime expiresUtc, bool splitSymbols, string splitDuration)
        {
            return new FakeBatchJob
            {
                Id = id,
                ExpiresUtc = expiresUtc,
                Sample = this.fixture.Databento.JobSample,
                Fields = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["dataset"] = Datasets.GlbxMdp3,
                    ["schema"] = Schema.Mbo,
                    ["symbols"] = Future,
                    ["start"] = "2026-10-15T00:00:00Z",
                    ["end"] = "2026-10-17T00:00:00Z",
                    ["encoding"] = "dbn",
                    ["compression"] = "zstd",
                    ["split_symbols"] = splitSymbols ? "true" : "false",
                    ["split_duration"] = splitDuration,
                },
            };
        }

        private string WriteFolder(string name, params DataFile[] files)
        {
            return this.WriteFolder(name, files, splitSymbols: true);
        }

        /// <summary>
        /// Writes an mbo batch folder of the future and the other symbol over the two days, as Databento writes one: its metadata, conditions, zstd DBN data files and a manifest
        /// listing them at their sizes
        /// </summary>
        private string WriteFolder(string name, DataFile[] files, bool splitSymbols = true, string splitDuration = "\"day\"", bool splitSize = false, DateTime? degradedDay = null)
        {
            string folder = Path.Combine(this.fixture.Cache.Folder, "Batch", name);
            Directory.CreateDirectory(folder);
            File.WriteAllText(
                Path.Combine(folder, "metadata.json"),
                Invariant($"{{ \"version\": 1, \"job_id\": \"GLBX-20261124-SAMPLE\", \"query\": {{ \"dataset\": \"{Datasets.GlbxMdp3}\", \"schema\": \"mbo\", ")
                    + Invariant($"\"symbols\": [ \"{Future}\", \"{Other}\" ], \"stype_in\": \"raw_symbol\", \"stype_out\": \"instrument_id\", \"start\": {ToNanoseconds(First)}, ")
                    + Invariant($"\"end\": {ToNanoseconds(Day.AddDays(1))}, \"limit\": null, \"encoding\": \"dbn\", \"compression\": \"zstd\" }}, \"customizations\": {{ \"pretty_px\": false, ")
                    + Invariant($"\"pretty_ts\": false, \"map_symbols\": false, \"split_symbols\": {(splitSymbols ? "true" : "false")}, \"split_duration\": {splitDuration}, ")
                    + Invariant($"\"split_size\": {(splitSize ? "1000000000" : "null")}, \"packaging\": null, \"delivery\": \"download\" }} }}"));
            File.WriteAllText(
                Path.Combine(folder, "condition.json"),
                "[ " + string.Join(", ", new[] { First, Day }.Select(day => Invariant($"{{ \"date\": \"{day:yyyy-MM-dd}\", \"condition\": \"{(day == degradedDay ? "degraded" : "available")}\" }}")))
                    + " ]");
            List<string> fileEntries = new();
            foreach(DataFile file in files)
            {
                byte[] dbnBytes = FakeDbnStream.Build(Datasets.GlbxMdp3, Schema.Mbo, file.Symbols, new DateTimeOffset(file.Day), new DateTimeOffset(file.Day.AddDays(1)), file.Records);
                byte[] compressedBytes;
                using(Compressor compressor = new())
                {
                    compressedBytes = compressor.Wrap(dbnBytes).ToArray();
                }

                string fileName = Invariant($"glbx-mdp3-{file.Day:yyyyMMdd}.{file.Symbol}{(file.Part == null ? string.Empty : "." + file.Part)}.mbo.dbn.zst");
                File.WriteAllBytes(Path.Combine(folder, fileName), compressedBytes);
                fileEntries.Add(Invariant($"{{ \"filename\": \"{fileName}\", \"size\": {compressedBytes.Length} }}"));
            }

            File.WriteAllText(Path.Combine(folder, "manifest.json"), "{ \"job_id\": \"GLBX-20261124-SAMPLE\", \"files\": [ " + string.Join(", ", fileEntries) + " ] }");
            return folder;
        }

        private string DayFilePath(string symbol, DateTime day)
        {
            return DayFileName.GetPath(this.fixture.Cache.MonthDirectory(Datasets.GlbxMdp3, Schema.Mbo, day.Year, day.Month), symbol, day, CacheMetadata.UtcCutoff, DbnDayFile.Extension);
        }

        private Task<MboRecordDbn[]> ReadDayFileAsync(string symbol, DateTime day)
        {
            return DayFile.ReadAsync(this.DayFilePath(symbol, day), DayFileFormats.Mbo, CancellationToken.None);
        }

        private async Task SaveDayFileAsync(string symbol, DateTime day, MboRecordDbn[] records)
        {
            CacheMetadata.EnsureCreated(this.fixture.Cache.Root);
            Assert.IsTrue(await DayFile.WriteAsync(this.DayFilePath(symbol, day), DayFileFormats.Mbo, Datasets.GlbxMdp3, symbol, day, records, overwrite: false, CancellationToken.None));
        }

        private int CountMboFiles()
        {
            string root = Path.Combine(this.fixture.Cache.Root, Datasets.GlbxMdp3);
            return Directory.Exists(root) ? Directory.GetFiles(root, "*" + DbnDayFile.Extension, SearchOption.AllDirectories).Length : 0;
        }

        /// <summary>
        /// A data file of the folder: the symbols its DBN metadata maps, the symbol and day it is named after, its records, and its part when split by size
        /// </summary>
        private sealed record DataFile(string[] Symbols, string Symbol, DateTime Day, MboRecordDbn[] Records, string Part = null)
        {
            public DataFile(string symbol, DateTime day, MboRecordDbn[] records, string part = null)
                : this(new[] { symbol }, symbol, day, records, part)
            {
            }
        }
    }
}
