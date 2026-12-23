// Ignore Spelling: Mbo dbnday

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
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
    /// Batch folders and batch jobs of mbo, split any way: each data file, or each group of files split by size, is read once as a stream, its records spilled in the order read into a
    /// scratch file per symbol-day, and each scratch file then written into its <c>.dbnday</c> file, so no day is held in memory and none is saved before all its records are read.
    /// </summary>
    [TestClass]
    public sealed class CachedDatabentoClientMboBatchTests
    {
        private const string Future = "ESZ6";

        private const string Other = "NQZ6";

        private static readonly DateTime First = Day.AddDays(-1);

        private CachedClientFixture fixture;

        private string scratchFolder;

        [TestInitialize]
        public void TestInitialize()
        {
            this.fixture = new CachedClientFixture();
            this.fixture.Databento.List(Future, Other);
            this.scratchFolder = Path.Combine(this.fixture.Cache.Folder, "Scratch");
            Directory.CreateDirectory(this.scratchFolder);
        }

        [TestCleanup]
        public void TestCleanup()
        {
            this.fixture.Dispose();
        }

        [TestMethod]
        public async Task IngestBatchFolderAsync_SplitBySymbolAndDay_SavesEachFileAsItsDbnDayFile()
        {
            string folder = this.WriteFolder(
                "split",
                new DataFile(Future, First, MboAt(Future, First, 1, 2)),
                new DataFile(Future, Day, MboAt(Future, Day, 3, 4, 5)),
                new DataFile(Other, First, MboAt(Other, First, 6)),
                new DataFile(Other, Day, MboAt(Other, Day, 7, 8)));
            FakeProgress<BatchProgress> progress = new();
            using(CachedDatabentoClient client = this.CreateClient())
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
                this.AssertNoScratchLeft();
            }
        }

        [TestMethod]
        public async Task IngestBatchFolderAsync_DeletesSpillFoldersLeftOverADayAgo_AndKeepsTheRest()
        {
            DateTime nowUtc = this.fixture.Clock.GetUtcNow().UtcDateTime;
            string stale = this.ScratchEntry("spill_0123456789abcdef0123456789abcdef", nowUtc.AddDays(-1).AddMinutes(-1));
            string recent = this.ScratchEntry("spill_fedcba9876543210fedcba9876543210", nowUtc.AddHours(-23));
            string other = this.ScratchEntry("GLBX-20261124-ABCDEF", nowUtc.AddDays(-30));
            string folder = this.WriteFolder("sweep", new DataFile(Future, Day, MboAt(Future, Day, 3)));
            using(CachedDatabentoClient client = this.CreateClient())
            {
                await client.IngestBatchFolderAsync(folder);

                Assert.IsFalse(Directory.Exists(stale), "a spill folder left over by a process that ended");
                Assert.IsTrue(Directory.Exists(recent), "a spill folder of a recent ingest may still be in use");
                Assert.IsTrue(Directory.Exists(other), "only spill folders are swept");
                CollectionAssert.AreEquivalent(new[] { recent, other }, Directory.GetFileSystemEntries(this.scratchFolder));
            }
        }

        [TestMethod]
        public async Task IngestBatchFolderAsync_NotSplitBySymbol_DeinterleavesEachFile_KeepingTheFilesOrder()
        {
            MboRecordDbn[] firstDay = Interleave(MboAt(Future, First, 1, 3), MboAt(Other, First, 2, 4));
            MboRecordDbn[] secondDay = Interleave(MboAt(Future, Day, 5, 5, 7), MboAt(Other, Day, 5, 6));
            string folder = this.WriteFolder(
                "notBySymbol",
                splitSymbols: false,
                files: new[] { new DataFile(new[] { Future, Other }, "all", First, firstDay), new DataFile(new[] { Future, Other }, "all", Day, secondDay) });
            using(CachedDatabentoClient client = this.CreateClient())
            {
                BatchReport report = await client.IngestBatchFolderAsync(folder);

                Assert.AreEqual(4, report.SymbolDaysSaved);
                CollectionAssert.AreEqual(Hours(First, 1, 3), ReceivedTimes(await this.ReadDayFileAsync(Future, First)));
                CollectionAssert.AreEqual(Hours(First, 2, 4), ReceivedTimes(await this.ReadDayFileAsync(Other, First)));
                CollectionAssert.AreEqual(
                    secondDay.Where(record => record.Symbol == Future).Select(record => record.OrderId).ToArray(),
                    (await this.ReadDayFileAsync(Future, Day)).Select(record => record.OrderId).ToArray(),
                    "records of the same time keep the file's order");
                Assert.IsTrue((await this.ReadDayFileAsync(Other, Day)).All(record => record.Symbol == Other));
                this.AssertNoScratchLeft();
            }
        }

        [TestMethod]
        [DataRow("\"week\"")]
        [DataRow("null")]
        public async Task IngestBatchFolderAsync_OneFileOfBothDays_SavesEachSymbolDay(string splitDuration)
        {
            MboRecordDbn[] records = MboAt(Future, First, 1).Concat(MboAt(Other, First, 2)).Concat(MboAt(Future, Day, 3)).Concat(MboAt(Other, Day, 4)).ToArray();
            string folder = this.WriteFolder("whole", splitSymbols: false, splitDuration: splitDuration, files: new[] { new DataFile(new[] { Future, Other }, "all", First, records) });
            using(CachedDatabentoClient client = this.CreateClient())
            {
                BatchReport report = await client.IngestBatchFolderAsync(folder);

                Assert.AreEqual(4, report.SymbolDaysSaved);
                CollectionAssert.AreEqual(Hours(Day, 3), ReceivedTimes(await this.ReadDayFileAsync(Future, Day)));
                CollectionAssert.AreEqual(Hours(First, 2), ReceivedTimes(await this.ReadDayFileAsync(Other, First)));
            }
        }

        [TestMethod]
        public async Task IngestBatchFolderAsync_SplitBySize_JoinsTheParts_OfASymbolDay_EvenSortedApart()
        {
            string folder = this.WriteFolder(
                "size",
                splitSize: true,
                files: new[]
                {
                    new DataFile(Future, Day, MboAt(Future, Day, 1, 2), "a"),
                    new DataFile(Other, Day, MboAt(Other, Day, 3), "b"),
                    new DataFile(new[] { Future }, "ZZZ", Day, MboAt(Future, Day, 4), "c"),
                    new DataFile(Future, First, MboAt(Future, First, 5), "a"),
                    new DataFile(Future, First, MboAt(Future, First, 6), "b"),
                });
            using(CachedDatabentoClient client = this.CreateClient(options => options.EmptyDayPolicy = EmptyDayPolicy.Never))
            {
                BatchReport report = await client.IngestBatchFolderAsync(folder);

                Assert.AreEqual(3, report.SymbolDaysSaved);
                CollectionAssert.AreEqual(Hours(Day, 1, 2, 4), ReceivedTimes(await this.ReadDayFileAsync(Future, Day)));
                CollectionAssert.AreEqual(Hours(First, 5, 6), ReceivedTimes(await this.ReadDayFileAsync(Future, First)));
                this.AssertNoScratchLeft();
            }
        }

        [TestMethod]
        public async Task IngestBatchFolderAsync_ManyRecordsOfADay_AreSavedInTheFilesOrder()
        {
            double[] hours = Enumerable.Range(0, 1300).Select(i => i * 24.0 / 1300).ToArray();
            MboRecordDbn[] records = Interleave(MboAt(Future, Day, hours), MboAt(Other, Day, hours));
            string folder = this.WriteFolder("many", splitSymbols: false, files: new[] { new DataFile(new[] { Future, Other }, "all", Day, records) });
            using(CachedDatabentoClient client = this.CreateClient(options => options.EmptyDayPolicy = EmptyDayPolicy.Never))
            {
                BatchReport report = await client.IngestBatchFolderAsync(folder);

                Assert.AreEqual(2, report.SymbolDaysSaved);
                CollectionAssert.AreEqual(Hours(Day, hours), ReceivedTimes(await this.ReadDayFileAsync(Future, Day)));
                CollectionAssert.AreEqual(Hours(Day, hours), ReceivedTimes(await this.ReadDayFileAsync(Other, Day)));
                this.AssertNoScratchLeft();
            }
        }

        [TestMethod]
        public async Task IngestBatchFolderAsync_CanceledWhileAGroupIsRead_SavesNoDayOfIt_AndLeavesNoScratch()
        {
            double[] hours = Enumerable.Range(0, 1300).Select(i => i * 12.0 / 1300).ToArray();
            string folder = this.WriteFolder(
                "canceled",
                splitSymbols: false,
                splitSize: true,
                files: new[]
                {
                    new DataFile(new[] { Future, Other }, "all", Day, Interleave(MboAt(Future, Day, hours), MboAt(Other, Day, hours)), "a"),
                    new DataFile(new[] { Future, Other }, "all", Day, MboAt(Future, Day, 13), "b"),
                });
            using(CancellationTokenSource cancellation = new())
            using(CachedDatabentoClient client = this.CreateClient())
            {
                CancelAfterAFileRead progress = new(cancellation);

                try
                {
                    await client.IngestBatchFolderAsync(folder, progress, cancellation.Token);
                    Assert.Fail("The ingest was not canceled.");
                }
                catch(OperationCanceledException)
                {
                    // canceled once the first file was read
                }

                Assert.IsFalse(File.Exists(this.DayFilePath(Future, Day)));
                Assert.IsFalse(File.Exists(this.DayFilePath(Other, Day)));
                this.AssertNoScratchLeft();
            }
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task IngestBatchFolderAsync_FileThatCannotBeRead_SavesNoDayOfIt_AndLeavesNoScratch(bool isDamagedRatherThanCut)
        {
            MboRecordDbn[] records = Interleave(MboAt(Future, Day, Enumerable.Range(0, 10_000).Select(i => i / 1000.0).ToArray()), MboAt(Other, Day, 1));
            string folder = this.WriteFolder(
                "cut",
                splitSymbols: false,
                files: new[] { new DataFile(new[] { Future, Other }, "all", First, MboAt(Future, First, 1)), new DataFile(new[] { Future, Other }, "all", Day, records) });
            string unreadableFile = Directory.GetFiles(folder, "*20261016*").Single();
            byte[] fileBytes = File.ReadAllBytes(unreadableFile);
            if(isDamagedRatherThanCut)
            {
                // the frame header's descriptor byte, right after the magic number, with the bit zstd reserves set
                fileBytes[4] = 0xFF;
            }
            else
            {
                fileBytes = fileBytes.Take(fileBytes.Length / 2).ToArray();
            }

            File.WriteAllBytes(unreadableFile, fileBytes);
            File.Delete(Path.Combine(folder, "manifest.json"));
            using(CachedDatabentoClient client = this.CreateClient())
            {
                await Assert.ThrowsExceptionAsync<InvalidDataException>(() => client.IngestBatchFolderAsync(folder));

                CollectionAssert.AreEqual(Hours(First, 1), ReceivedTimes(await this.ReadDayFileAsync(Future, First)), "the file read before is saved");
                Assert.IsFalse(File.Exists(this.DayFilePath(Future, Day)));
                Assert.IsFalse(File.Exists(this.DayFilePath(Other, Day)));
                this.AssertNoScratchLeft();
            }
        }

        [TestMethod]
        public async Task IngestBatchFolderAsync_SymbolDayAlreadyCached_IsKept_AndTheOthersOfItsFileSaved()
        {
            await this.SaveDayFileAsync(Future, Day, MboAt(Future, Day, 9));
            string folder = this.WriteFolder(
                "cached",
                splitSymbols: false,
                files: new[] { new DataFile(new[] { Future, Other }, "all", Day, Interleave(MboAt(Future, Day, 1, 3), MboAt(Other, Day, 2))) });
            using(CachedDatabentoClient client = this.CreateClient(options => options.EmptyDayPolicy = EmptyDayPolicy.Never))
            {
                BatchReport report = await client.IngestBatchFolderAsync(folder);

                Assert.AreEqual(1, report.SymbolDaysSaved);
                Assert.AreEqual(1, report.SymbolDaysAlreadyCached);
                CollectionAssert.AreEqual(Hours(Day, 9), ReceivedTimes(await this.ReadDayFileAsync(Future, Day)));
                CollectionAssert.AreEqual(Hours(Day, 2), ReceivedTimes(await this.ReadDayFileAsync(Other, Day)));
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
            using(CachedDatabentoClient client = this.CreateClient(options => options.EmptyDayPolicy = EmptyDayPolicy.Never))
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
            using(CachedDatabentoClient client = this.CreateClient(options => options.EmptyDayPolicy = EmptyDayPolicy.CacheAlways))
            {
                BatchReport report = await client.IngestBatchFolderAsync(folder);

                Assert.AreEqual(2, report.SymbolDaysSaved);
                Assert.AreEqual(2, report.SymbolDaysSavedEmpty);
                Assert.AreEqual(0, (await this.ReadDayFileAsync(Other, Day)).Length);
            }
        }

        [TestMethod]
        public async Task IngestBatchFolderAsync_DayNotFinal_IsLeftOut_AndItsRecordsNotSaved()
        {
            string folder = this.WriteFolder(
                "degraded",
                splitSymbols: false,
                splitDuration: "null",
                degradedDay: Day,
                files: new[] { new DataFile(new[] { Future, Other }, "all", First, MboAt(Future, First, 1).Concat(MboAt(Future, Day, 2)).ToArray()) });
            using(CachedDatabentoClient client = this.CreateClient(options => options.EmptyDayPolicy = EmptyDayPolicy.Never))
            {
                BatchReport report = await client.IngestBatchFolderAsync(folder);

                Assert.AreEqual(1, report.SymbolDaysSaved);
                CollectionAssert.AreEqual(new[] { Day }, report.DaysLeftOut.ToArray());
                Assert.IsFalse(File.Exists(this.DayFilePath(Future, Day)));
            }
        }

        [TestMethod]
        public async Task RunBatchJobAsync_Mbo_SubmitsAJobSplitBySymbolAndDay_AndSavesItsFilesAsDbnDayFiles()
        {
            this.fixture.Databento.JobSample = this.WriteFolder(
                "job",
                new DataFile(Future, First, MboAt(Future, First, 1)),
                new DataFile(Future, Day, MboAt(Future, Day, 2, 3)),
                new DataFile(Other, First, MboAt(Other, First, 4)),
                new DataFile(Other, Day, MboAt(Other, Day, 5)));
            using(CachedDatabentoClient client = this.CreateClient())
            {
                BatchReport report = await client.RunBatchJobAsync(Datasets.GlbxMdp3, Schema.Mbo, new[] { Future, Other }, new DateTimeOffset(First), DayEnd, 1m);

                FakeBatchJob job = this.fixture.Databento.Jobs.Single();
                Assert.AreEqual("mbo", job.Fields["schema"]);
                Assert.AreEqual("true", job.Fields["split_symbols"]);
                Assert.AreEqual("day", job.Fields["split_duration"]);
                Assert.AreEqual(4, report.SymbolDaysSaved);
                CollectionAssert.AreEqual(Hours(Day, 2, 3), ReceivedTimes(await this.ReadDayFileAsync(Future, Day)));
                this.AssertNoScratchLeft();
            }
        }

        [TestMethod]
        public async Task RunBatchJobAsync_Mbo_JobSubmittedBeforeNotSplitBySymbol_IsReused()
        {
            this.fixture.Databento.JobSample = this.WriteFolder(
                "reused",
                splitSymbols: false,
                files: new[] { new DataFile(new[] { Future, Other }, "all", First, MboAt(Future, First, 1)), new DataFile(new[] { Future, Other }, "all", Day, MboAt(Future, Day, 2)) });
            this.fixture.Databento.Jobs.Add(this.EarlierMboJob("EARLIER-NOT-BY-SYMBOL", this.fixture.Clock.GetUtcNow().UtcDateTime.AddDays(20)));
            using(CachedDatabentoClient client = this.CreateClient())
            {
                BatchReport report = await client.RunBatchJobAsync(Datasets.GlbxMdp3, Schema.Mbo, new[] { Future }, new DateTimeOffset(First), DayEnd, 1m);

                CollectionAssert.AreEqual(new[] { "EARLIER-NOT-BY-SYMBOL" }, report.ReusedJobIds.ToArray());
                Assert.AreEqual(0, report.JobIds.Count);
                Assert.AreEqual(2, report.SymbolDaysSaved);
            }
        }

        /// <summary>
        /// Creates MBO records of a symbol received at hours of a day, each with its own values and order id
        /// </summary>
        private static MboRecordDbn[] MboAt(string symbol, DateTime day, params double[] hours)
        {
            MboRecordDbn[] records = Enumerable.Range(1, hours.Length).Select(ArchiveTestRecords.CreateFullyPopulated<MboRecordDbn>).ToArray();
            for(int i = 0; i < records.Length; ++i)
            {
                records[i].Symbol = symbol;
                records[i].OrderId = (ulong)(i + 1);
                records[i].TsReceivedUtc = DateTime.SpecifyKind(day, DateTimeKind.Utc).AddHours(hours[i]);
            }

            return records;
        }

        /// <summary>
        /// Merges two symbols' records by received time, a tie going to the first symbol's, as Databento writes a file of several symbols
        /// </summary>
        private static MboRecordDbn[] Interleave(MboRecordDbn[] first, MboRecordDbn[] second)
        {
            return first.Select((record, i) => (record, rank: 0, i)).Concat(second.Select((record, i) => (record, rank: 1, i)))
                .OrderBy(entry => entry.record.TsReceivedUtc).ThenBy(entry => entry.rank).ThenBy(entry => entry.i)
                .Select(entry => entry.record)
                .ToArray();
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

        private CachedDatabentoClient CreateClient(Action<CachedDatabentoClientOptions> change = null)
        {
            return this.fixture.CreateClient(options =>
            {
                options.BatchDownloadFolder = this.scratchFolder;
                change?.Invoke(options);
            });
        }

        /// <summary>
        /// Creates a folder in the scratch folder, holding a file, last written at a time
        /// </summary>
        private string ScratchEntry(string name, DateTime lastWriteUtc)
        {
            string path = Path.Combine(this.scratchFolder, name);
            Directory.CreateDirectory(path);
            File.WriteAllBytes(Path.Combine(path, "0.dbn"), new byte[] { 1, 2, 3 });
            Directory.SetLastWriteTimeUtc(path, lastWriteUtc);
            return path;
        }

        private void AssertNoScratchLeft()
        {
            CollectionAssert.AreEqual(Array.Empty<string>(), Directory.GetFileSystemEntries(this.scratchFolder));
        }

        private FakeBatchJob EarlierMboJob(string id, DateTime expiresUtc)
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
                    ["split_symbols"] = "false",
                    ["split_duration"] = "day",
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
                byte[] dbnBytes = FakeDbnStream.Build(Datasets.GlbxMdp3, Schema.Mbo, file.Symbols, new DateTimeOffset(First), new DateTimeOffset(Day.AddDays(1)), file.Records);
                byte[] compressedBytes;
                using(Compressor compressor = new())
                {
                    compressedBytes = compressor.Wrap(dbnBytes).ToArray();
                }

                string fileName = Invariant($"glbx-mdp3-{file.Day:yyyyMMdd}.{file.Symbol}{(file.Part == null ? string.Empty : "." + file.Part)}.mbo.dbn.zst");
                File.WriteAllBytes(Path.Combine(folder, fileName), compressedBytes);
                string hash = Convert.ToHexString(SHA256.HashData(compressedBytes)).ToLowerInvariant();
                fileEntries.Add(Invariant($"{{ \"filename\": \"{fileName}\", \"size\": {compressedBytes.Length}, \"hash\": \"sha256:{hash}\" }}"));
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

        /// <summary>
        /// Cancels once the first data file is told read
        /// </summary>
        private sealed class CancelAfterAFileRead : IProgress<BatchProgress>
        {
            private readonly CancellationTokenSource cancellation;

            public CancelAfterAFileRead(CancellationTokenSource cancellation)
            {
                this.cancellation = cancellation;
            }

            public void Report(BatchProgress value)
            {
                if(value.FilesDone == 1)
                {
                    this.cancellation.Cancel();
                }
            }
        }

        /// <summary>
        /// A data file of the folder: the symbols its DBN metadata maps over the two days, the symbol and day it is named after, its records, and its part when split by size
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
