// Ignore Spelling: Cbbo

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.DataModel;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests.Export
{
    /// <summary>
    /// A whole export: its folder by <see cref="OutputDirectoryMode"/>, the checks before it reads anything, the manifest, and what a failed, canceled or interrupted run leaves;
    /// the export deletes nothing it cannot prove it wrote
    /// </summary>
    [TestClass]
    public class DatabentoCacheExportTests
    {
        private const string Call = "SPXW  261016C06600000";

        private const string Put = "SPXW  261016P06600000";

        private const string MonthFile = "dataset=OPRA.PILLAR/schema=cbbo-1m/month=2026-10/SPXW.OPT.parquet";

        private const string Stamp = "20261119T021530";

        private static readonly DateTime October15 = new(2026, 10, 15);

        private static readonly DateTime October16 = new(2026, 10, 16);

        private static readonly DateTime NowUtc = new(2026, 11, 19, 2, 15, 30, DateTimeKind.Utc);

        private CacheFixture cache;

        private string exports;

        [TestInitialize]
        public void TestInitialize()
        {
            this.cache = new CacheFixture();
            this.exports = Path.Combine(this.cache.Folder, "Exports");
            Directory.CreateDirectory(this.exports);
        }

        [TestCleanup]
        public void TestCleanup()
        {
            this.cache.Dispose();
        }

        [TestMethod]
        public void LeftOut_IsObsoleteAndForwardsToLeftOutFiles()
        {
            CacheExportReport report = new();
            report.FileLeftOut(MonthFile, "gone");

#pragma warning disable CS0618
            ExportLeftOutFile leftOutFile = report.LeftOut.Single();
#pragma warning restore CS0618
            Assert.AreEqual(MonthFile, leftOutFile.RelativePath);
            Assert.AreEqual(MonthFile, report.LeftOutFiles.Single().RelativePath);
            Assert.IsTrue(Attribute.IsDefined(typeof(CacheExportReport).GetProperty("LeftOut"), typeof(ObsoleteAttribute)));
        }

        [TestMethod]
        public void Path_IsObsoleteAndForwardsToRelativePath()
        {
            ExportLeftOutFile leftOutFile = new(MonthFile, "gone");

#pragma warning disable CS0618
            Assert.AreEqual(leftOutFile.RelativePath, leftOutFile.Path);
#pragma warning restore CS0618
            Assert.AreEqual(MonthFile, leftOutFile.RelativePath);
            Assert.IsTrue(Attribute.IsDefined(typeof(ExportLeftOutFile).GetProperty("Path"), typeof(ObsoleteAttribute)));
        }

        [TestMethod]
        public async Task Export_Timestamped_WritesANewFolderWithTheDatasetAndManifest()
        {
            this.cache.SaveCbbo(Call, October16, 6600.25, 6600.5);
            this.cache.SaveCbbo(Put, October15, 12.5);

            CacheExportReport report = await this.ExportAsync();

            string folder = Path.Combine(this.exports, Stamp);
            Assert.AreEqual(folder, report.ExportDirectory);
            CollectionAssert.AreEqual(new[] { MonthFile }, report.FilesWritten.ToArray(), "the report's paths use forward slashes, as the manifest's do");
            Assert.AreEqual(0, report.LeftOutFiles.Count);
            Assert.AreEqual(2L, report.SymbolDaysWritten);
            Assert.AreEqual(3L, report.RowsWritten);
            CollectionAssert.AreEquivalent(
                new[] { Path.Combine(folder, Relative(MonthFile)), Path.Combine(folder, "export-manifest.json"), Path.Combine(folder, "export-manifest.json.sha256") },
                Directory.GetFiles(folder, "*", SearchOption.AllDirectories),
                "no journal or temporary file is left");
            Assert.AreEqual(Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Sum(path => new FileInfo(path).Length), report.BytesWritten);

            using JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "export-manifest.json")));
            JsonElement root = manifest.RootElement;
            Assert.AreEqual(1, root.GetProperty("format_version").GetInt32());
            Assert.AreEqual(NowUtc, root.GetProperty("started_utc").GetDateTime());
            Assert.AreEqual("Month", root.GetProperty("options").GetProperty("partitioning").GetString());
            Assert.AreEqual(8192, root.GetProperty("options").GetProperty("row_group_size").GetInt32());
            JsonElement file = root.GetProperty("files").EnumerateArray().Single();
            Assert.AreEqual(MonthFile, file.GetProperty("path").GetString(), "the manifest's paths use forward slashes, as Hive readers do");
            Assert.AreEqual("2026-10-15", file.GetProperty("first_day").GetString());
            Assert.AreEqual("2026-10-16", file.GetProperty("last_day").GetString());
            Assert.AreEqual(2L, file.GetProperty("symbol_days").GetInt64());
            Assert.AreEqual(3L, file.GetProperty("rows").GetInt64());
            Assert.AreEqual(0, root.GetProperty("left_out").GetArrayLength());
        }

        [TestMethod]
        public async Task Export_Timestamped_WithALabel_TheLabelFirst()
        {
            this.cache.SaveCbbo(Call, October16, 6600.5);

            CacheExportReport report = await this.ExportAsync(options => options.Label = "FullData");

            Assert.AreEqual(Path.Combine(this.exports, "FullData_" + Stamp), report.ExportDirectory);
        }

        [TestMethod]
        public async Task Export_Timestamped_NameTaken_ASecondLater()
        {
            this.cache.SaveCbbo(Call, October16, 6600.5);
            Directory.CreateDirectory(Path.Combine(this.exports, Stamp));
            File.WriteAllText(Path.Combine(this.exports, "20261119T021531"), "a file of that name");

            CacheExportReport report = await this.ExportAsync();

            Assert.AreEqual(Path.Combine(this.exports, "20261119T021532"), report.ExportDirectory);
            Assert.AreEqual(0, Directory.GetFileSystemEntries(Path.Combine(this.exports, Stamp)).Length, "the folder there is left alone");
        }

        [TestMethod]
        public async Task Export_Progress_IsToldAsEachGroupMonthStarts_PacedByTheBytesRead()
        {
            long qqq = new FileInfo(this.cache.SaveCbbo("QQQ   261016C00500000", October16, 500.5)).Length;
            long spxw = new FileInfo(this.cache.SaveCbbo(Call, October16, 6600.5, 6600.75, 6601.0)).Length;
            long spy = new FileInfo(this.cache.SaveCbbo("SPY   261016C00600000", October16, 600.5)).Length;
            FakeTimeProvider clock = new(NowUtc);
            FakeProgress<CacheExportProgress> progress = new();

            // each group-month takes ten minutes of the export's clock
            CacheExportReport report = await this.ExportAsync(
                options =>
                {
                    options.Clock = clock;
                    options.Progress = progress;
                },
                export => export.OnGroupMonthExported = () => clock.Advance(TimeSpan.FromMinutes(10)));

            Assert.AreEqual(3, report.FilesWritten.Count);
            Assert.AreEqual(3, progress.Reports.Count);
            CacheExportProgress first = progress.Reports[0];
            Assert.AreEqual(Datasets.OpraPillar, first.Dataset);
            Assert.AreEqual(Schema.ConsolidatedBBO1Min, first.Schema);
            Assert.AreEqual("QQQ.OPT", first.Group);
            Assert.AreEqual(2026, first.Year);
            Assert.AreEqual(10, first.Month);
            Assert.AreEqual(1, first.GroupMonthNumber);
            Assert.AreEqual(3, first.PlannedGroupMonths);
            Assert.AreEqual(0, first.GroupMonthsFinished);
            Assert.AreEqual(0L, first.BytesDone);
            Assert.AreEqual(qqq + spxw + spy, first.PlannedBytes, "the day files read");
            Assert.AreEqual(0.0, first.PercentDone);
            Assert.AreEqual(TimeSpan.Zero, first.Elapsed);
            Assert.IsNull(first.EstimatedRemaining, "nothing is done to estimate by");

            CacheExportProgress last = progress.Reports[2];
            Assert.AreEqual("SPY.OPT", last.Group);
            Assert.AreEqual(3, last.GroupMonthNumber);
            Assert.AreEqual(3, last.PlannedGroupMonths);
            Assert.AreEqual(2, last.GroupMonthsFinished);
            Assert.AreEqual(qqq + spxw, last.BytesDone);
            Assert.AreEqual(100.0 * (qqq + spxw) / (qqq + spxw + spy), last.PercentDone, 1e-9, "not two group-months of three");
            Assert.AreEqual(TimeSpan.FromMinutes(20), last.Elapsed);
            Assert.AreEqual(TimeSpan.FromTicks((long)((double)TimeSpan.FromMinutes(10).Ticks * spy / spxw)), last.EstimatedRemaining, "the bytes left at the pace since the first group-month ended");
        }

        [TestMethod]
        public async Task Export_ProgressOfADayOfACompactedMonth_PlansThatDaysShareOfTheArchive()
        {
            this.cache.SaveCbbo(Call, October15, 6600.25);
            this.cache.SaveCbbo(Call, October16, 6600.5);
            await new DatabentoArchiveCompactor(this.cache.CreateOptions(new FakeTimeProvider(NowUtc))).CompactAsync();
            long archiveBytes = this.cache.CbboArchiveFileNames().Sum(name => new FileInfo(Path.Combine(this.cache.CbboDirectory, name)).Length);
            FakeProgress<CacheExportProgress> progress = new();

            await this.ExportAsync(options =>
            {
                options.FirstDay = new DateOnly(2026, 10, 16);
                options.LastDay = new DateOnly(2026, 10, 16);
                options.Progress = progress;
            });

            Assert.AreEqual((long)((double)archiveBytes / 31), progress.Reports.Single().PlannedBytes, "one day of October's 31 is read");
        }

        [TestMethod]
        public async Task Export_ProgressThatThrows_DoesNotStopTheExport()
        {
            this.cache.SaveCbbo(Call, October16, 6600.5);
            this.cache.SaveCbbo("SPY   261016C00600000", October16, 600.5);
            FakeProgress<CacheExportProgress> progress = new()
            {
                Failure = new InvalidOperationException("The progress handler failed."),
            };

            CacheExportReport report = await this.ExportAsync(options => options.Progress = progress);

            Assert.AreEqual(2, progress.Reports.Count);
            Assert.AreEqual(2, report.FilesWritten.Count);
            Assert.AreEqual(0, report.LeftOutFiles.Count);
            Assert.IsTrue(File.Exists(Path.Combine(report.ExportDirectory, "export-manifest.json")), "progress is diagnostic, so its failure leaves the export whole");
        }

        [TestMethod]
        public async Task Export_ProgressSetAfterTheExportIsCreated_IsNotTold()
        {
            this.cache.SaveCbbo(Call, October16, 6600.5);
            CacheExportOptions options = new()
            {
                CacheRoot = this.cache.Root,
                ParentDirectory = this.exports,
                Clock = new FakeTimeProvider(NowUtc),
            };
            DatabentoCacheExport export = new(options);
            FakeProgress<CacheExportProgress> progress = new();
            options.Progress = progress;

            await export.ExportAsync();

            Assert.AreEqual(0, progress.Reports.Count, "the options are copied");
        }

        [TestMethod]
        public async Task Export_EmptyRange_PublishesAnEmptyExportWithItsManifest()
        {
            this.cache.SaveCbbo(Call, October16, 6600.5);

            CacheExportReport report = await this.ExportAsync(options => options.Groups = new[] { "SPY.OPT" });

            Assert.AreEqual(0, report.FilesWritten.Count);
            CollectionAssert.AreEquivalent(
                new[] { "export-manifest.json", "export-manifest.json.sha256" },
                Directory.EnumerateFileSystemEntries(report.ExportDirectory).Select(Path.GetFileName).ToArray());
        }

        [TestMethod]
        public async Task Export_Fixed_MissingFolder_Created()
        {
            this.cache.SaveCbbo(Call, October16, 6600.5);

            CacheExportReport report = await this.ExportAsync(Fixed);

            Assert.AreEqual(Path.Combine(this.exports, "Latest"), report.ExportDirectory);
            Assert.IsTrue(File.Exists(Path.Combine(this.exports, "Latest", Relative(MonthFile))));
        }

        [TestMethod]
        public async Task Export_Fixed_PreviousExport_Replaced()
        {
            this.cache.SaveCbbo(Call, October16, 6600.5);
            await this.ExportAsync(options =>
            {
                Fixed(options);
                options.Partitioning = ExportPartitioning.Day;
            });

            CacheExportReport report = await this.ExportAsync(Fixed);

            string folder = Path.Combine(this.exports, "Latest");
            CollectionAssert.AreEquivalent(
                new[] { Path.Combine(folder, Relative(MonthFile)), Path.Combine(folder, "export-manifest.json"), Path.Combine(folder, "export-manifest.json.sha256") },
                Directory.GetFiles(folder, "*", SearchOption.AllDirectories));
            CollectionAssert.AreEqual(new[] { Path.Combine(folder, "dataset=OPRA.PILLAR") }, Directory.GetDirectories(folder), "the day partition's folders are gone");
            Assert.AreEqual(1, report.FilesWritten.Count);
        }

        [TestMethod]
        public async Task Export_Fixed_AFileItDoesNotRecognize_StopsNamingIt_NothingDeleted()
        {
            this.cache.SaveCbbo(Call, October16, 6600.5);
            await this.ExportAsync(Fixed);
            string folder = Path.Combine(this.exports, "Latest");
            string foreign = Path.Combine(folder, "dataset=OPRA.PILLAR", "notes.txt");
            File.WriteAllText(foreign, "mine");
            string[] before = Directory.GetFiles(folder, "*", SearchOption.AllDirectories);

            InvalidOperationException exception = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => this.ExportAsync(Fixed));

            StringAssert.Contains(exception.Message, foreign);
            StringAssert.Contains(exception.Message, "by hand");
            CollectionAssert.AreEquivalent(before, Directory.GetFiles(folder, "*", SearchOption.AllDirectories));
        }

        [TestMethod]
        public async Task Export_Fixed_AnOlderManifestVersion_Stops_NothingDeleted()
        {
            this.cache.SaveCbbo(Call, October16, 6600.5);
            string folder = Path.Combine(this.exports, "Latest");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "export-manifest.json"), "{\"format_version\":0,\"files\":[{\"path\":\"a.parquet\"}]}");
            File.WriteAllText(Path.Combine(folder, "a.parquet"), "old");

            InvalidOperationException exception = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => this.ExportAsync(Fixed));

            StringAssert.Contains(exception.Message, "a.parquet");
            Assert.IsTrue(File.Exists(Path.Combine(folder, "a.parquet")));
        }

        [TestMethod]
        public async Task Export_Fixed_AFileOfThePreviousExportHeldOpen_StopsWithTheManifestKept_ARerunFinishes()
        {
            if(!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("Only Windows refuses to delete a file held open.");
            }

            this.cache.SaveCbbo(Call, October16, 6600.5);
            await this.ExportAsync(Fixed);
            string folder = Path.Combine(this.exports, "Latest");
            string held = Path.Combine(folder, Relative(MonthFile));

            using(new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                await Assert.ThrowsExceptionAsync<IOException>(() => this.ExportAsync(Fixed));
            }

            Assert.IsTrue(File.Exists(held), "the folder is set aside before anything is deleted, which a held file stops");
            Assert.IsTrue(File.Exists(Path.Combine(folder, "export-manifest.json")));
            CacheExportReport report = await this.ExportAsync(Fixed);
            Assert.AreEqual(1, report.FilesWritten.Count);
        }

        [TestMethod]
        public async Task Export_Fixed_ASecondRunWhileTheFirstWrites_Refused()
        {
            this.cache.SaveCbbo(Call, October16, 6600.5);
            Exception second = null;

            CacheExportReport report = await this.ExportAsync(Fixed, export => export.OnGroupMonthExported = () =>
            {
                second = Assert.ThrowsException<IOException>(() => this.ExportAsync(Fixed).GetAwaiter().GetResult());
            });

            StringAssert.Contains(second.Message, "another export");
            Assert.AreEqual(1, report.FilesWritten.Count);
        }

        [TestMethod]
        [DataRow("Timestamped, in the cache root")]
        [DataRow("Fixed, the cache root")]
        [DataRow("Fixed, holding the cache root")]
        public async Task Export_ExportFolderOverlapsTheCache_Refused(string overlap)
        {
            this.cache.SaveCbbo(Call, October16, 6600.5);
            string[] before = this.cache.CacheFiles();

            ArgumentException exception = await Assert.ThrowsExceptionAsync<ArgumentException>(() => this.ExportAsync(options =>
            {
                switch(overlap)
                {
                    case "Timestamped, in the cache root":
                        options.ParentDirectory = this.cache.Root;
                        break;
                    case "Fixed, the cache root":
                        options.OutputDirectoryMode = OutputDirectoryMode.Fixed;
                        options.ParentDirectory = Path.GetDirectoryName(this.cache.Root) + Path.DirectorySeparatorChar;
                        options.Label = Path.GetFileName(this.cache.Root);
                        break;
                    default:
                        options.OutputDirectoryMode = OutputDirectoryMode.Fixed;
                        options.ParentDirectory = Path.GetDirectoryName(this.cache.Folder);
                        options.Label = Path.GetFileName(this.cache.Folder);
                        break;
                }
            }));

            StringAssert.Contains(exception.Message, "cache root");
            CollectionAssert.AreEqual(before, this.cache.CacheFiles());
        }

        [TestMethod]
        public async Task Export_DirectoryMissing_Refused()
        {
            this.cache.SaveCbbo(Call, October16, 6600.5);
            string missing = Path.Combine(this.cache.Folder, "Missing");

            DirectoryNotFoundException exception = await Assert.ThrowsExceptionAsync<DirectoryNotFoundException>(() => this.ExportAsync(options => options.ParentDirectory = missing));

            StringAssert.Contains(exception.Message, missing);
            Assert.IsFalse(Directory.Exists(missing));
        }

        [TestMethod]
        public async Task Export_RestoreMarker_RefusesTheStart()
        {
            this.cache.SaveCbbo(Call, October16, 6600.5);
            CacheRestoreMarker.Write(this.cache.Root, "20261118T000000", NowUtc);

            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => this.ExportAsync());

            Assert.AreEqual(0, Directory.GetFileSystemEntries(this.exports).Length);
        }

        [TestMethod]
        [DataRow(OutputDirectoryMode.Timestamped, "a restore starts")]
        [DataRow(OutputDirectoryMode.Timestamped, "it fails")]
        [DataRow(OutputDirectoryMode.Timestamped, "it is canceled")]
        [DataRow(OutputDirectoryMode.Fixed, "a restore starts")]
        [DataRow(OutputDirectoryMode.Fixed, "it fails")]
        [DataRow(OutputDirectoryMode.Fixed, "it is canceled")]
        public async Task Export_Stopped_DeletesItsOwnFilesOnly(OutputDirectoryMode mode, string ending)
        {
            this.cache.SaveCbbo(Call, October16, 6600.5);
            this.cache.SaveCbbo("SPY   261016C00600000", October16, 600.5);
            using CancellationTokenSource cancellation = new();
            string mine = null;

            Task export = this.ExportAsync(
                options =>
                {
                    options.OutputDirectoryMode = mode;
                    options.Label = mode == OutputDirectoryMode.Fixed ? "Latest" : null;
                },
                export => export.OnGroupMonthExported = () =>
                {
                    string folder = Directory.GetDirectories(this.exports).Single();
                    mine = Path.Combine(folder, "mine.txt");
                    File.WriteAllText(mine, "someone else's");
                    switch(ending)
                    {
                        case "a restore starts":
                            CacheRestoreMarker.Write(this.cache.Root, "20261118T000000", NowUtc);
                            break;
                        case "it fails":
                            throw new IOException("The disk is full.");
                        default:
                            cancellation.Cancel();
                            break;
                    }
                },
                cancellation.Token);

            await Assert.ThrowsExceptionAsync<Exception>(async () =>
            {
                try
                {
                    await export;
                }
                catch(Exception ex)
                {
                    throw new Exception(ex.GetType().Name, ex);
                }
            });

            CollectionAssert.AreEqual(new[] { mine }, Directory.GetFiles(this.exports, "*", SearchOption.AllDirectories), "only the file the export did not write is left");
            CollectionAssert.AreEqual(Array.Empty<string>(), Directory.GetDirectories(Path.GetDirectoryName(mine)), "and no partition folder the export made");
        }

        [TestMethod]
        [DataRow(OutputDirectoryMode.Timestamped)]
        [DataRow(OutputDirectoryMode.Fixed)]
        public async Task Export_FailsAfterAFileLeftOut_DeletesEveryFileItWrote_ARerunSucceeds(OutputDirectoryMode mode)
        {
            // October 15 is left out first, its folders removed, then October 16 is written
            this.cache.WriteUnreadableCbbo(Put, October15);
            this.cache.SaveCbbo(Call, October16, 6600.5);
            Action<CacheExportOptions> configure = options =>
            {
                options.OutputDirectoryMode = mode;
                options.Label = mode == OutputDirectoryMode.Fixed ? "Latest" : null;
                options.Partitioning = ExportPartitioning.Day;
            };

            await Assert.ThrowsExceptionAsync<IOException>(() => this.ExportAsync(configure, export => export.OnGroupMonthExported = () => throw new IOException("The disk is full.")));

            CollectionAssert.AreEqual(
                Array.Empty<string>(),
                Directory.GetFileSystemEntries(this.exports, "*", SearchOption.AllDirectories).Where(entry => !Directory.Exists(entry) || Directory.EnumerateFileSystemEntries(entry).Any()).ToArray(),
                "no file is left, the journal included");

            CacheExportReport report = await this.ExportAsync(configure);

            CollectionAssert.AreEqual(new[] { "dataset=OPRA.PILLAR/schema=cbbo-1m/day=2026-10-16/SPXW.OPT.parquet" }, report.FilesWritten.ToArray());
        }

        [TestMethod]
        public async Task Export_IncompleteExportsEarlierRunsLeft_TheirOwnFilesDeleted_OthersKept()
        {
            this.cache.SaveCbbo(Call, October16, 6600.5);
            string clean = this.WriteInterruptedExport("20261101T000000");
            string withOthers = this.WriteInterruptedExport("FullData_20261102T000000");
            File.WriteAllText(Path.Combine(withOthers, "mine.txt"), "someone else's");
            string complete = this.WriteInterruptedExport("20261103T000000");
            File.WriteAllText(Path.Combine(complete, "export-manifest.json"), "{}");
            string notOurs = this.WriteInterruptedExport("Something");

            CacheExportReport report = await this.ExportAsync();

            Assert.IsFalse(Directory.Exists(clean));
            CollectionAssert.AreEqual(new[] { clean }, report.IncompleteExportsDeleted.ToArray());
            CollectionAssert.AreEqual(new[] { Path.Combine(withOthers, "mine.txt") }, Directory.GetFiles(withOthers, "*", SearchOption.AllDirectories));
            CollectionAssert.AreEqual(new[] { withOthers }, report.IncompleteExportsKept.ToArray());
            Assert.IsTrue(File.Exists(Path.Combine(complete, Relative(MonthFile))), "a folder with a manifest is a finished export");
            Assert.IsTrue(File.Exists(Path.Combine(notOurs, Relative(MonthFile))), "a folder of another name is not ours");
        }

        [TestMethod]
        public async Task Export_Fixed_AnInterruptedRunsFiles_Recognized()
        {
            this.cache.SaveCbbo(Call, October16, 6600.5);
            this.WriteInterruptedExport("Latest");

            CacheExportReport report = await this.ExportAsync(Fixed);

            Assert.AreEqual(1, report.FilesWritten.Count);
            Assert.IsFalse(File.Exists(Path.Combine(this.exports, "Latest", ".exporting")));
        }

        [TestMethod]
        [DataRow(OutputDirectoryMode.Timestamped, "a temporary file")]
        [DataRow(OutputDirectoryMode.Timestamped, "empty partition folders")]
        [DataRow(OutputDirectoryMode.Timestamped, "an entry deleted with its folders")]
        [DataRow(OutputDirectoryMode.Fixed, "a temporary file")]
        [DataRow(OutputDirectoryMode.Fixed, "empty partition folders")]
        [DataRow(OutputDirectoryMode.Fixed, "an entry deleted with its folders")]
        public async Task Export_IncompleteExportWithNoManifest_EverythingItsJournalListsDeleted(OutputDirectoryMode mode, string left)
        {
            this.cache.SaveCbbo(Call, October16, 6600.5);
            bool fixedMode = mode == OutputDirectoryMode.Fixed;
            string folder = this.WriteInterruptedExport(fixedMode ? "Latest" : "20261101T000000");

            // the day file listed first in the journal, and what a stopped run left of it: a temporary file, its empty folders, or nothing
            const string DayFile = "dataset=OPRA.PILLAR/schema=cbbo-1m/day=2026-10-15/SPXW.OPT.parquet";
            string dayFilePath = Path.Combine(folder, Relative(DayFile));
            switch(left)
            {
                case "a temporary file":
                    Directory.CreateDirectory(Path.GetDirectoryName(dayFilePath));
                    File.WriteAllText(dayFilePath + ".writing", "partial");
                    break;
                case "empty partition folders":
                    Directory.CreateDirectory(Path.GetDirectoryName(dayFilePath));
                    break;
            }

            File.WriteAllText(Path.Combine(folder, ".exporting"), DayFile + "\n" + MonthFile + "\n");

            CacheExportReport report = await this.ExportAsync(options =>
            {
                if(fixedMode)
                {
                    Fixed(options);
                }
            });

            CollectionAssert.AreEqual(new[] { MonthFile }, report.FilesWritten.ToArray());
            Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(dayFilePath)), "nothing of the stopped run is left");
            Assert.IsFalse(Directory.Exists(folder + ".deleting"));
            if(!fixedMode)
            {
                Assert.IsFalse(Directory.Exists(folder));
                CollectionAssert.AreEqual(new[] { folder }, report.IncompleteExportsDeleted.ToArray());
                CollectionAssert.AreEqual(Array.Empty<string>(), report.IncompleteExportsKept.ToArray());
            }
        }

        [TestMethod]
        public async Task Export_LeftOutFile_InTheReportAndTheManifest_RestPublished()
        {
            string unreadable = this.cache.WriteUnreadableCbbo(Call, October16);
            this.cache.SaveCbbo(Put, October15, 12.5);

            CacheExportReport report = await this.ExportAsync(options => options.Partitioning = ExportPartitioning.Day);

            CollectionAssert.AreEqual(new[] { "dataset=OPRA.PILLAR/schema=cbbo-1m/day=2026-10-15/SPXW.OPT.parquet" }, report.FilesWritten.ToArray());
            ExportLeftOutFile left = report.LeftOutFiles.Single();
            Assert.AreEqual("dataset=OPRA.PILLAR/schema=cbbo-1m/day=2026-10-16/SPXW.OPT.parquet", left.RelativePath);
            StringAssert.Contains(left.Reason, Path.GetFileName(unreadable));

            using JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(report.ExportDirectory, "export-manifest.json")));
            JsonElement leftOut = manifest.RootElement.GetProperty("left_out").EnumerateArray().Single();
            Assert.AreEqual("dataset=OPRA.PILLAR/schema=cbbo-1m/day=2026-10-16/SPXW.OPT.parquet", leftOut.GetProperty("path").GetString());
            Assert.AreEqual(left.Reason, leftOut.GetProperty("reason").GetString());
        }

        [TestMethod]
        [DataRow("a parent folder")]
        [DataRow("an absolute path")]
        [DataRow("a backslash")]
        public async Task Export_Fixed_AManifestEntryOutsideTheFolder_Stops_NothingOutsideDeleted(string entry)
        {
            this.cache.SaveCbbo(Call, October16, 6600.5);
            string outside = Path.Combine(this.exports, "outside.txt");
            File.WriteAllText(outside, "not the export's");
            string folder = Path.Combine(this.exports, "Latest");
            Directory.CreateDirectory(folder);
            string path = entry switch
            {
                "a parent folder" => "../outside.txt",
                "an absolute path" => outside.Replace('\\', '/'),
                _ => "..\\outside.txt",
            };
            File.WriteAllText(Path.Combine(folder, "export-manifest.json"), JsonSerializer.Serialize(new { format_version = 1, files = new[] { new { path } } }));

            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => this.ExportAsync(Fixed), entry);

            Assert.IsTrue(File.Exists(outside), entry);
        }

        [TestMethod]
        [DataRow("a parent folder")]
        [DataRow("an absolute path")]
        [DataRow("NULs a power cut left")]
        public async Task Export_IncompleteExport_AJournalEntryOutsideTheFolder_NothingOutsideDeleted_TheFolderKept(string entry)
        {
            this.cache.SaveCbbo(Call, October16, 6600.5);
            string outside = Path.Combine(this.exports, "outside.txt");
            File.WriteAllText(outside, "not the export's");
            string folder = this.WriteInterruptedExport("20261101T000000");
            string line = entry switch
            {
                "a parent folder" => "../outside.txt",
                "an absolute path" => outside.Replace('\\', '/'),
                _ => "\0\0\0\0",
            };
            File.AppendAllText(Path.Combine(folder, ".exporting"), line + "\n");

            CacheExportReport report = await this.ExportAsync();

            Assert.IsTrue(File.Exists(outside), entry);
            Assert.IsFalse(File.Exists(Path.Combine(folder, Relative(MonthFile))), "the journal's good entries are still deleted");
            CollectionAssert.AreEqual(new[] { folder }, report.IncompleteExportsKept.ToArray(), entry);
            Assert.AreEqual(1, report.FilesWritten.Count, "a bad journal does not stop the export");
        }

        [TestMethod]
        public async Task Export_IncompleteExport_AnUnfinishedLastJournalLine_NotTrusted()
        {
            this.cache.SaveCbbo(Call, October16, 6600.5);
            string folder = this.WriteInterruptedExport("20261101T000000");
            File.WriteAllText(Path.Combine(folder, "b.parquet"), "the line was not finished");
            File.AppendAllText(Path.Combine(folder, ".exporting"), "b.parquet");

            CacheExportReport report = await this.ExportAsync();

            Assert.IsTrue(File.Exists(Path.Combine(folder, "b.parquet")), "a line with no end was never finished, so its file was never created by the export");
            CollectionAssert.AreEqual(new[] { folder }, report.IncompleteExportsKept.ToArray());
        }

        [TestMethod]
        [DataRow("notes", "notes")]
        [DataRow("notes/inner/deeper", "notes")]
        [DataRow("dataset=OPRA.PILLAR/schema=cbbo-1m/month=2026-09", "dataset=OPRA.PILLAR/schema=cbbo-1m/month=2026-09")]
        [DataRow("dataset=XNAS.ITCH/schema=trades/month=2026-10", "dataset=XNAS.ITCH")]
        public async Task Export_Fixed_AnEmptyFolderItDidNotMake_StopsNamingIt_NothingDeleted(string created, string named)
        {
            this.cache.SaveCbbo(Call, October16, 6600.5);
            await this.ExportAsync(Fixed);
            string folder = Path.Combine(this.exports, "Latest");
            string[] before = Directory.GetFileSystemEntries(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray();
            Directory.CreateDirectory(Path.Combine(folder, Relative(created)));

            InvalidOperationException exception = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => this.ExportAsync(Fixed));

            StringAssert.Contains(exception.Message, Path.Combine(folder, Relative(named)) + ",");
            Assert.IsTrue(Directory.Exists(Path.Combine(folder, Relative(created))));
            CollectionAssert.IsSubsetOf(before, Directory.GetFileSystemEntries(folder, "*", SearchOption.AllDirectories), "the previous export is kept whole");
            Assert.IsFalse(File.Exists(Path.Combine(folder, ".exporting")));
        }

        [TestMethod]
        public async Task Export_Fixed_AnEmptyFolderInTheExportSetAsideToBeDeleted_StopsNamingIt_KeptUntilCleanedByHand()
        {
            this.cache.SaveCbbo(Call, October16, 6600.5);
            await this.ExportAsync(Fixed);
            string folder = Path.Combine(this.exports, "Latest");

            // a run a power cut stopped while it deleted the previous export, which also holds a folder no export made
            string deleting = folder + ".deleting";
            string[] previous = Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(folder, path).Replace('\\', '/')).ToArray();
            File.WriteAllText(Path.Combine(folder, ".exporting"), string.Join("\n", previous) + "\n");
            Directory.Move(folder, deleting);
            string notes = Path.Combine(deleting, "notes");
            Directory.CreateDirectory(notes);

            InvalidOperationException exception = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => this.ExportAsync(Fixed));

            StringAssert.Contains(exception.Message, notes);
            Assert.IsTrue(Directory.Exists(notes));
            Assert.IsFalse(File.Exists(Path.Combine(deleting, Relative(MonthFile))), "the export's own files are deleted");
            Assert.IsFalse(Directory.Exists(folder));
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => this.ExportAsync(Fixed), "every run stops until it is cleaned by hand");
            Assert.IsTrue(Directory.Exists(notes));

            Directory.Delete(notes);
            CacheExportReport report = await this.ExportAsync(Fixed);

            CollectionAssert.AreEqual(new[] { MonthFile }, report.FilesWritten.ToArray());
            Assert.IsFalse(Directory.Exists(deleting));
        }

        [TestMethod]
        [DataRow(ExportPartitioning.Month)]
        [DataRow(ExportPartitioning.Day)]
        public async Task Export_Fixed_EveryFileLeftOut_NoFolderLeftBehind_ARerunReplacesTheExport(ExportPartitioning partitioning)
        {
            this.cache.WriteUnreadableCbbo(Call, October16);
            string folder = Path.Combine(this.exports, "Latest");

            await this.ExportAsync(options =>
            {
                Fixed(options);
                options.Partitioning = partitioning;
            });

            CollectionAssert.AreEqual(Array.Empty<string>(), Directory.GetDirectories(folder), "the partition folders made for the file left out are removed");

            CacheExportReport report = await this.ExportAsync(options =>
            {
                Fixed(options);
                options.Partitioning = partitioning;
            });

            Assert.AreEqual(0, report.FilesWritten.Count);
            Assert.AreEqual(1, report.LeftOutFiles.Count);
            CollectionAssert.AreEqual(Array.Empty<string>(), Directory.GetDirectories(folder));
        }

        [TestMethod]
        public async Task Export_EveryFileOfAPartitionLeftOut_ItsFolderRemoved_AFolderOfAnotherFileKept()
        {
            // SPX.OPT is exported before SPXW.OPT, so its file is in the folder when SPXW's is left out
            this.cache.WriteUnreadableCbbo(Put, October15);
            this.cache.WriteUnreadableCbbo(Call, October16);
            this.cache.SaveCbbo("SPX   261016C06600000", October16, 6600.5);

            CacheExportReport report = await this.ExportAsync(options => options.Partitioning = ExportPartitioning.Day);

            string schemaFolder = Path.Combine(report.ExportDirectory, "dataset=OPRA.PILLAR", "schema=cbbo-1m");
            Assert.AreEqual(2, report.LeftOutFiles.Count);
            CollectionAssert.AreEqual(new[] { Path.Combine(schemaFolder, "day=2026-10-16") }, Directory.GetDirectories(schemaFolder));
            CollectionAssert.AreEqual(new[] { "SPX.OPT.parquet" }, Directory.GetFiles(Path.Combine(schemaFolder, "day=2026-10-16")).Select(Path.GetFileName).ToArray());
        }

        [TestMethod]
        public async Task Export_IncompleteExport_AnEmptyFolderItDidNotMake_Kept()
        {
            this.cache.SaveCbbo(Call, October16, 6600.5);
            string folder = this.WriteInterruptedExport("20261101T000000");
            Directory.CreateDirectory(Path.Combine(folder, "notes"));

            CacheExportReport report = await this.ExportAsync();

            Assert.IsTrue(Directory.Exists(Path.Combine(folder, "notes")));
            CollectionAssert.AreEqual(new[] { folder }, report.IncompleteExportsKept.ToArray());
        }

        [TestMethod]
        public async Task Export_Fixed_AJunctionInTheFolder_Stops_ItsTargetUntouched()
        {
            if(!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("Junctions are Windows'.");
            }

            this.cache.SaveCbbo(Call, October16, 6600.5);
            await this.ExportAsync(Fixed);
            string folder = Path.Combine(this.exports, "Latest");
            string partition = Path.Combine(folder, "dataset=OPRA.PILLAR");
            string moved = Path.Combine(this.cache.Folder, "Moved");
            Directory.Move(partition, moved);
            CreateJunction(partition, moved);
            try
            {
                await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => this.ExportAsync(Fixed));

                Assert.IsTrue(File.Exists(Path.Combine(moved, "schema=cbbo-1m", "month=2026-10", "SPXW.OPT.parquet")));
            }
            finally
            {
                Directory.Delete(partition);
            }
        }

        [TestMethod]
        public async Task Export_Fixed_AManifestWithNoFormatVersion_Stops()
        {
            this.cache.SaveCbbo(Call, October16, 6600.5);
            string folder = Path.Combine(this.exports, "Latest");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "export-manifest.json"), "{\"files\":[{\"path\":\"a.parquet\"}]}");
            File.WriteAllText(Path.Combine(folder, "a.parquet"), "old");

            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => this.ExportAsync(Fixed));

            Assert.IsTrue(File.Exists(Path.Combine(folder, "a.parquet")));
        }

        [TestMethod]
        public async Task Export_Timestamped_ACacheRootNamedLikeALabel_NotRefused()
        {
            this.cache.SaveCbbo(Call, October16, 6600.5);

            CacheExportReport report = await this.ExportAsync(options =>
            {
                options.ParentDirectory = this.cache.Folder;
                options.Label = Path.GetFileName(this.cache.Root);
            });

            Assert.AreEqual(Path.Combine(this.cache.Folder, Path.GetFileName(this.cache.Root) + "_" + Stamp), report.ExportDirectory);
        }

        [TestMethod]
        public async Task Export_TheManifest_RecordsEachFilesSizeAndWriteTime_WithItsHashBeside()
        {
            this.cache.SaveCbbo(Call, October16, 6600.5);

            CacheExportReport report = await this.ExportAsync();

            string manifestPath = Path.Combine(report.ExportDirectory, "export-manifest.json");
            using JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
            JsonElement file = manifest.RootElement.GetProperty("files").EnumerateArray().Single();
            FileInfo written = new(Path.Combine(report.ExportDirectory, Relative(MonthFile)));
            Assert.AreEqual(written.Length, file.GetProperty("bytes").GetInt64());
            Assert.AreEqual(written.LastWriteTimeUtc, file.GetProperty("last_write_utc").GetDateTime().ToUniversalTime());
            string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(manifestPath))).ToLowerInvariant();
            Assert.AreEqual(hash + "  export-manifest.json\n", File.ReadAllText(manifestPath + ".sha256"), "the sha256sum format, so sha256sum -c checks it");
        }

        [TestMethod]
        [DataRow("the manifest edited")]
        [DataRow("the manifest's hash gone")]
        [DataRow("a file replaced")]
        [DataRow("a file replaced, its write time kept")]
        [DataRow("a file's write time changed")]
        [DataRow("a file gone")]
        public async Task Export_Fixed_ThePreviousExportNotAsItsManifestSays_Stops_NothingDeleted(string change)
        {
            this.cache.SaveCbbo(Call, October16, 6600.5);
            this.cache.SaveCbbo(Put, October15, 12.5);
            await this.ExportAsync(options =>
            {
                Fixed(options);
                options.Partitioning = ExportPartitioning.Day;
            });
            string folder = Path.Combine(this.exports, "Latest");
            string manifest = Path.Combine(folder, "export-manifest.json");
            string file = Path.Combine(folder, Relative("dataset=OPRA.PILLAR/schema=cbbo-1m/day=2026-10-16/SPXW.OPT.parquet"));
            switch(change)
            {
                case "the manifest edited":
                    File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("\"rows\"", " \"rows\""));
                    break;
                case "the manifest's hash gone":
                    File.Delete(manifest + ".sha256");
                    break;
                case "a file replaced":
                    File.WriteAllText(file, "someone else's");
                    break;
                case "a file replaced, its write time kept":
                    DateTime written = File.GetLastWriteTimeUtc(file);
                    File.WriteAllText(file, "someone else's");
                    File.SetLastWriteTimeUtc(file, written);
                    break;
                case "a file's write time changed":
                    File.SetLastWriteTimeUtc(file, File.GetLastWriteTimeUtc(file).AddSeconds(1));
                    break;
                default:
                    File.Delete(file);
                    break;
            }

            string[] before = Directory.GetFiles(folder, "*", SearchOption.AllDirectories);

            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => this.ExportAsync(Fixed), change);

            CollectionAssert.AreEquivalent(before, Directory.GetFiles(folder, "*", SearchOption.AllDirectories), change);
        }

        [TestMethod]
        public async Task Export_Fixed_ACleanupAPowerCutStopped_ARerunFinishesIt()
        {
            this.cache.SaveCbbo(Call, October16, 6600.5);
            this.cache.SaveCbbo(Put, October15, 12.5);
            await this.ExportAsync(options =>
            {
                Fixed(options);
                options.Partitioning = ExportPartitioning.Day;
            });
            string folder = Path.Combine(this.exports, "Latest");

            // what a run leaves when a power cut stops it while it deletes the previous export: the folder set aside, its journal listing
            // every file of it, some of them gone
            string deleting = folder + ".deleting";
            string[] previous = Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(folder, path).Replace('\\', '/')).ToArray();
            File.WriteAllText(Path.Combine(folder, ".exporting"), string.Join("\n", previous) + "\n");
            Directory.Move(folder, deleting);
            File.Delete(Path.Combine(deleting, Relative("dataset=OPRA.PILLAR/schema=cbbo-1m/day=2026-10-15/SPXW.OPT.parquet")));
            CacheExportReport report = await this.ExportAsync(Fixed);

            CollectionAssert.AreEqual(new[] { MonthFile }, report.FilesWritten.ToArray());
            Assert.IsFalse(Directory.Exists(deleting));
        }

        /// <summary>
        /// Creates a junction, which Windows lets any user create, unlike a symbolic link
        /// </summary>
        private static void CreateJunction(string junction, string target)
        {
            using System.Diagnostics.Process process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", Invariant($"/c mklink /J \"{junction}\" \"{target}\""))
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            process.WaitForExit();
            Assert.AreEqual(0, process.ExitCode, process.StandardError.ReadToEnd());
        }

        private static string Relative(string path)
        {
            return path.Replace('/', Path.DirectorySeparatorChar);
        }

        private static void Fixed(CacheExportOptions options)
        {
            options.OutputDirectoryMode = OutputDirectoryMode.Fixed;
            options.Label = "Latest";
        }

        /// <summary>
        /// Writes what a run a power cut stopped leaves: a folder with a data file and the journal naming it, and no manifest
        /// </summary>
        private string WriteInterruptedExport(string name)
        {
            string folder = Path.Combine(this.exports, name);
            Directory.CreateDirectory(Path.Combine(folder, Path.GetDirectoryName(Relative(MonthFile))));
            File.WriteAllText(Path.Combine(folder, Relative(MonthFile)), "partial");
            File.WriteAllText(Path.Combine(folder, ".exporting"), MonthFile + "\n");

            return folder;
        }

        private Task<CacheExportReport> ExportAsync(Action<CacheExportOptions> configure = null, Action<DatabentoCacheExport> configureExport = null, CancellationToken cancellationToken = default)
        {
            CacheExportOptions options = new()
            {
                CacheRoot = this.cache.Root,
                ParentDirectory = this.exports,
                Clock = new FakeTimeProvider(NowUtc),
            };
            configure?.Invoke(options);
            DatabentoCacheExport export = new(options);
            configureExport?.Invoke(export);

            return export.ExportAsync(cancellationToken);
        }
    }
}
