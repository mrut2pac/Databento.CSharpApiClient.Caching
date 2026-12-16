using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Backup;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.Caching.UnitTests.Backup;
using Databento.CSharpApiClient.DataModel.Dbn;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests
{
    /// <summary>
    /// The whole cache in one tar checked against its manifest, put into the store and restorable, the backups the retention does not keep deleted, a failure thrown with nothing left in the store,
    /// and a cache being restored, locked, or holding too many day files refused
    /// </summary>
    [TestClass]
    public class DatabentoCacheBackupTests
    {
        private const string Name = "20261119T021530";

        private const string FullFile = "OPRA.PILLAR/cbbo-1m/2026/10/SPXW.OPT_2026-10.UTC_20261118T021500.full.parquet";

        private const string CallDayFile = "OPRA.PILLAR/cbbo-1m/2026/10/16/SPXW%20%20261016C06600000_2026-10-16.UTC.dbn.zst";

        private const string OhlcvDayFile = "XNAS.ITCH/ohlcv-1d/2026/10/16/SPY_2026-10-16.UTC.dbn.zst";

        private static readonly DateTime NowUtc = new(2026, 11, 19, 2, 15, 30, 500, DateTimeKind.Utc);

        private CacheFixture cache;

        private string StoreFolder => Path.Combine(this.cache.Folder, "Backups");

        private string StagingFolder => Path.Combine(this.cache.Folder, "Staging");

        private string BackupTar => Path.Combine(this.StoreFolder, Name + ".tar");

        [TestInitialize]
        public void TestInitialize()
        {
            this.cache = new CacheFixture();
        }

        [TestCleanup]
        public void TestCleanup()
        {
            this.cache.Dispose();
        }

        [TestMethod]
        public async Task BackUp_OwnerLockHeld_LeavesItOut()
        {
            this.WriteCacheFiles();
            using(CacheOwnerLock.Take(this.cache.Root))
            {
                await this.CreateBackup().BackUpAsync();
            }

            List<KeyValuePair<string, byte[]>> entries = BackupTarTestFiles.ReadEntries(this.BackupTar);
            Assert.IsFalse(entries.Any(entry => entry.Key == CacheOwnerLock.FileName));
            CollectionAssert.AreEqual(this.RelativeCacheFiles().Append("manifest.json").ToArray(), entries.Select(entry => entry.Key).ToArray());
        }

        [TestMethod]
        public async Task BackUp_JsonDayFileOfBefore1_7_IsCopiedButNotCountedAsADayFile()
        {
            const string JsonDayFile = "OPRA.PILLAR/cbbo-1m/2026/10/SPXW%20%20261016P06600000_2026-10-16.UTC.json.gz";
            this.WriteCacheFiles();
            this.WriteCacheFile(JsonDayFile, 6);

            CacheBackupReport report = await this.CreateBackup().BackUpAsync();

            CollectionAssert.Contains(BackupTarTestFiles.ReadEntries(this.BackupTar).Select(entry => entry.Key).ToArray(), JsonDayFile);
            Assert.AreEqual(2, report.DayFileCount);
        }

        [TestMethod]
        public async Task BackUp_Cache_IsATarOfEveryFileAndItsManifest()
        {
            this.WriteCacheFiles();

            CacheBackupReport report = await this.CreateBackup().BackUpAsync();

            string[] cacheFiles = this.RelativeCacheFiles();
            CollectionAssert.Contains(cacheFiles, "metadata.json");
            List<KeyValuePair<string, byte[]>> entries = BackupTarTestFiles.ReadEntries(this.BackupTar);
            CollectionAssert.AreEqual(cacheFiles.Append("manifest.json").ToArray(), entries.Select(entry => entry.Key).ToArray(), "every file, then the manifest");
            foreach(string file in cacheFiles)
            {
                CollectionAssert.AreEqual(File.ReadAllBytes(this.CachePath(file)), entries.Single(entry => entry.Key == file).Value, file);
            }

            BackupManifest manifest = JsonSerializer.Deserialize<BackupManifest>(entries[^1].Value);
            Assert.AreEqual(new DateTime(2026, 11, 19, 2, 15, 30, DateTimeKind.Utc), manifest.RunStartUtc, "to the second, as the name");
            Assert.IsFalse(Encoding.UTF8.GetString(entries[^1].Value).Contains("part", StringComparison.Ordinal), "a backup of one tar has the manifest of before parts");
            CollectionAssert.AreEqual(cacheFiles, manifest.Files.Select(file => file.RelativePath).ToArray());
            foreach(BackupManifestFile file in manifest.Files)
            {
                byte[] bytes = File.ReadAllBytes(this.CachePath(file.RelativePath));
                Assert.AreEqual(bytes.Length, file.Size, file.RelativePath);
                Assert.AreEqual(BackupTarTestFiles.Sha256(bytes), file.Sha256, file.RelativePath);
            }

            Assert.AreEqual(BackupTarTestFiles.Sha256(File.ReadAllBytes(this.BackupTar)) + "  " + Name + ".tar\n", File.ReadAllText(this.BackupTar + ".sha256"));
            Assert.AreEqual(Name, report.Name);
            Assert.AreEqual(cacheFiles.Length, report.FileCount);
            Assert.AreEqual(manifest.TotalBytes, report.TotalBytes);
            Assert.AreEqual(2, report.DayFileCount, "the two day files; the archive file and metadata.json are no day files");
            Assert.AreEqual(0, report.OldBackupsDeleted);
            Assert.IsFalse(Directory.Exists(this.StagingFolder), "the staging folder, left empty, is deleted");
            Assert.IsFalse(File.Exists(Path.Combine(this.cache.Root, CacheRootLock.FileName)), "the lock is released");
        }

        [TestMethod]
        public async Task BackUp_CompactedCacheRestoredLater_ServesTheBackedUpDays()
        {
            DateTime october16 = new(2026, 10, 16);
            this.cache.SaveCbbo("SPXW  261016C06600000", october16, 6600.5, 6601.5);
            FakeTimeProvider clock = new(NowUtc);
            await new DatabentoArchiveCompactor(this.cache.CreateOptions(clock)).CompactAsync();
            CbboRecordDbn[] served = await this.cache.ReadServedCbboAsync("SPXW  261016C06600000", october16);
            Assert.AreEqual(2, served.Length);
            await this.CreateBackup().BackUpAsync();

            foreach(string archiveFile in Directory.GetFiles(this.cache.Root, "*.parquet", SearchOption.AllDirectories))
            {
                File.Delete(archiveFile);
            }

            Assert.IsNull(await this.cache.ReadServedCbboAsync("SPXW  261016C06600000", october16), "the archive is gone");
            await new DatabentoCacheRestore(new CacheRestoreOptions
            {
                CacheRoot = this.cache.Root,
                Store = new LocalDirectoryBackupStore(this.StoreFolder),
                StagingFolder = this.StagingFolder,
            }).RestoreAsync(Name);

            CollectionAssert.AreEqual(
                served.Select(record => record.Price).ToArray(),
                (await this.cache.ReadServedCbboAsync("SPXW  261016C06600000", october16)).Select(record => record.Price).ToArray());
        }

        [TestMethod]
        public async Task BackUp_StoreRefusingThePut_ThrowsAndDeletesNoBackup()
        {
            this.WriteCacheFiles();
            this.WriteFakeBackup("20261101T000000");
            FakeBackupStore store = new(new LocalDirectoryBackupStore(this.StoreFolder))
            {
                FailPuts = true,
            };

            await Assert.ThrowsExceptionAsync<IOException>(() => this.CreateBackup(retention: BackupRetention.KeepLast(1), store: store).BackUpAsync());

            this.AssertStoreHolds("20261101T000000");
            Assert.IsFalse(Directory.Exists(this.StagingFolder), "the staged tar is deleted, and the staging folder the run created with it");
        }

        [TestMethod]
        public async Task BackUp_TarAlreadyStaged_IsReplacedByTheNewOne()
        {
            // a tar a stopped backup of the same second left
            Directory.CreateDirectory(this.StagingFolder);
            File.WriteAllBytes(Path.Combine(this.StagingFolder, Name + ".tar.staging"), new byte[] { 1 });
            this.WriteCacheFiles();

            await this.CreateBackup().BackUpAsync();

            Assert.AreEqual(this.RelativeCacheFiles().Length + 1, BackupTarTestFiles.ReadEntries(this.BackupTar).Count);
        }

        [TestMethod]
        public async Task BackUp_LeftStagingTar_IsDeletedAndOtherFilesKept()
        {
            Directory.CreateDirectory(this.StagingFolder);
            File.WriteAllBytes(Path.Combine(this.StagingFolder, "20261118T021530.tar.staging"), new byte[] { 1 });
            File.WriteAllBytes(Path.Combine(this.StagingFolder, "20261118T021530.part002.tar.staging"), new byte[] { 1 });
            string other = Path.Combine(this.StagingFolder, "Notes", "keep.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(other));
            File.WriteAllBytes(other, new byte[] { 1 });

            // a backup another store keeps here is no staged tar
            File.WriteAllBytes(Path.Combine(this.StagingFolder, "20261118T021530.tar"), new byte[] { 1 });
            this.WriteCacheFiles();

            await this.CreateBackup().BackUpAsync();

            Assert.IsFalse(File.Exists(Path.Combine(this.StagingFolder, "20261118T021530.tar.staging")));
            Assert.IsFalse(File.Exists(Path.Combine(this.StagingFolder, "20261118T021530.part002.tar.staging")), "a part a stopped split backup left");
            Assert.IsTrue(File.Exists(other));
            Assert.IsTrue(File.Exists(Path.Combine(this.StagingFolder, "20261118T021530.tar")));
        }

        [TestMethod]
        public async Task BackUp_MoreBackupsThanKept_DeletesTheOldestAndNothingElseOfTheFolder()
        {
            string[] older = Enumerable.Range(1, 3).Select(day => Invariant($"202611{day:00}T000000")).ToArray();
            foreach(string backup in older)
            {
                this.WriteFakeBackup(backup);
            }

            File.WriteAllBytes(Path.Combine(this.StoreFolder, "notes.txt"), new byte[] { 1 });
            this.WriteCacheFiles();

            CacheBackupReport report = await this.CreateBackup(retention: BackupRetention.KeepLast(2)).BackUpAsync();

            Assert.AreEqual(2, report.OldBackupsDeleted);
            this.AssertStoreHolds(older[2], Name);
            Assert.IsTrue(File.Exists(Path.Combine(this.StoreFolder, "notes.txt")));
        }

        [TestMethod]
        public async Task BackUp_CalendarRetention_KeepsTheMonthAndTheLastOfTheMonthBefore()
        {
            foreach(string backup in new[] { "20260915T000000", "20261001T000000", "20261031T000000", "20261101T000000" })
            {
                this.WriteFakeBackup(backup);
            }

            this.WriteCacheFiles();

            CacheBackupReport report = await this.CreateBackup(retention: BackupRetention.Calendar(1)).BackUpAsync();

            Assert.AreEqual(2, report.OldBackupsDeleted);
            this.AssertStoreHolds("20261031T000000", "20261101T000000", Name);
        }

        [TestMethod]
        public async Task BackUp_RootWithoutMetadataButFiles_IsRefusedAndKeepsTheOldBackups()
        {
            this.WriteFakeBackup("20261101T000000");
            this.WriteCacheFiles();
            File.Delete(Path.Combine(this.cache.Root, CacheMetadata.FileName));

            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => this.CreateBackup(retention: BackupRetention.KeepLast(1)).BackUpAsync());

            this.AssertStoreHolds("20261101T000000");
        }

        [TestMethod]
        public async Task BackUp_EmptyCacheRoot_FailsAndKeepsTheOldBackups()
        {
            // a wrongly mapped or recreated cache root must not push the good backups out one run at a time
            this.WriteFakeBackup("20261101T000000");
            File.Delete(Path.Combine(this.cache.Root, CacheMetadata.FileName));

            await Assert.ThrowsExceptionAsync<IOException>(() => this.CreateBackup(retention: BackupRetention.KeepLast(1)).BackUpAsync());

            this.AssertStoreHolds("20261101T000000");
        }

        [TestMethod]
        public async Task BackUp_NoCacheRoot_Throws()
        {
            Directory.Delete(this.cache.Root, recursive: true);

            await Assert.ThrowsExceptionAsync<DirectoryNotFoundException>(() => this.CreateBackup().BackUpAsync());
        }

        [TestMethod]
        public async Task BackUp_MetadataOfAnotherVersion_IsRefused()
        {
            File.WriteAllText(Path.Combine(this.cache.Root, CacheMetadata.FileName), "{\"format_version\": 3, \"day_cutoff\": \"UTC\"}");

            await Assert.ThrowsExceptionAsync<InvalidDataException>(() => this.CreateBackup().BackUpAsync());
        }

        [TestMethod]
        public async Task BackUp_DayFilesUpToTheMax_IsTaken()
        {
            this.WriteCacheFiles();

            CacheBackupReport report = await this.CreateBackup(maxBackupDayFiles: 2).BackUpAsync();

            Assert.AreEqual(2, report.DayFileCount);
            Assert.IsTrue(File.Exists(this.BackupTar));
        }

        [TestMethod]
        public async Task BackUp_MoreDayFilesThanTheMax_IsRefusedAndTouchesNothing()
        {
            this.WriteFakeBackup("20261101T000000");
            this.WriteCacheFiles();

            InvalidOperationException exception = await Assert.ThrowsExceptionAsync<InvalidOperationException>(
                () => this.CreateBackup(retention: BackupRetention.KeepLast(1), maxBackupDayFiles: 1).BackUpAsync());

            StringAssert.Contains(exception.Message, "MaxBackupDayFiles");
            this.AssertStoreHolds("20261101T000000");
            Assert.IsFalse(Directory.Exists(this.StagingFolder), "nothing written into staging");
        }

        [TestMethod]
        public async Task BackUp_MoreDayFilesThanTheMaxForced_TakesTheCacheAsItIs()
        {
            this.WriteFakeBackup("20261101T000000");
            this.WriteCacheFiles();

            CacheBackupReport report = await this.CreateBackup(retention: BackupRetention.KeepLast(1), maxBackupDayFiles: 1).BackUpAsync(force: true);

            CollectionAssert.AreEqual(
                this.RelativeCacheFiles().Append("manifest.json").ToArray(),
                BackupTarTestFiles.ReadEntries(this.BackupTar).Select(entry => entry.Key).ToArray(),
                "every file, day files included");
            Assert.AreEqual(2, report.DayFileCount);
            Assert.AreEqual(1, report.OldBackupsDeleted, "a forced backup keeps the same retention");
            this.AssertStoreHolds(Name);
        }

        [TestMethod]
        [DataRow(false, DisplayName = "not forced")]
        [DataRow(true, DisplayName = "forced")]
        public async Task BackUp_RestoreMarkerInTheCacheRoot_IsRefusedAndTouchesNothing(bool force)
        {
            // a half-restored cache must not become the newest backup and push a good one out
            this.WriteFakeBackup("20261101T000000");
            this.WriteCacheFiles();
            File.WriteAllText(Path.Combine(this.cache.Root, CacheRestoreMarker.FileName), "backup 20261101T000000");

            InvalidOperationException exception = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => this.CreateBackup(retention: BackupRetention.KeepLast(1)).BackUpAsync(force));

            StringAssert.Contains(exception.Message, "20261101T000000");
            this.AssertStoreHolds("20261101T000000");
        }

        [TestMethod]
        public async Task BackUp_LockHeldByACompaction_IsRefusedAndTouchesNothing()
        {
            this.WriteFakeBackup("20261101T000000");
            this.WriteCacheFiles();

            using(CacheRootLock.Take(this.cache.Root, "the compaction"))
            {
                await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => this.CreateBackup(retention: BackupRetention.KeepLast(1)).BackUpAsync());
            }

            this.AssertStoreHolds("20261101T000000");
        }

        [TestMethod]
        public async Task Compact_WhileABackupHoldsTheLock_IsRefused()
        {
            this.cache.SaveCbbo("SPXW  261016C06600000", new DateTime(2026, 10, 16), 6600.5);
            FakeBackupStore store = new(new LocalDirectoryBackupStore(this.StoreFolder));
            DatabentoArchiveCompactor compactor = new(this.cache.CreateOptions(new FakeTimeProvider(NowUtc)));
            Exception refused = null;
            store.Putting = () => refused = Assert.ThrowsExceptionAsync<InvalidOperationException>(() => compactor.CompactAsync()).GetAwaiter().GetResult();

            await this.CreateBackup(store: store).BackUpAsync();

            Assert.IsNotNull(refused);
            StringAssert.Contains(refused.Message, CacheRootLock.FileName);
        }

        [TestMethod]
        [DataRow("io", DisplayName = "an I/O failure")]
        [DataRow("other", DisplayName = "any other failure, as a remote store's")]
        [DataRow("canceled", DisplayName = "a cancellation")]
        public async Task BackUp_RetentionFailing_LeavesTheOldBackupsAndTheBackupStands(string failure)
        {
            this.WriteFakeBackup("20261101T000000");
            this.WriteCacheFiles();
            FakeBackupStore store = new(new LocalDirectoryBackupStore(this.StoreFolder))
            {
                RetentionFailure = failure switch
                {
                    "io" => new IOException("The store is offline."),
                    "canceled" => new OperationCanceledException(),
                    _ => new InvalidOperationException("The store refuses."),
                },
            };

            CacheBackupReport report = await this.CreateBackup(retention: BackupRetention.KeepLast(1), store: store).BackUpAsync();

            Assert.AreEqual(0, report.OldBackupsDeleted);
            this.AssertStoreHolds("20261101T000000", Name);
        }

        [TestMethod]
        public async Task BackUp_StoreThatCopiesTheTar_LeavesNothingInStaging()
        {
            this.WriteCacheFiles();
            FakeBackupStore store = new(new LocalDirectoryBackupStore(this.StoreFolder))
            {
                CopyPuts = true,
            };

            await this.CreateBackup(store: store).BackUpAsync();

            this.AssertStoreHolds(Name);
            Assert.IsFalse(Directory.Exists(this.StagingFolder), "the copied tar is deleted, and the staging folder it left empty");
        }

        [TestMethod]
        public void Constructor_FoldersHoldingOneAnother_Throw()
        {
            Assert.ThrowsException<ArgumentException>(() => this.CreateBackup(staging: Path.Combine(this.cache.Root, "Staging")));
            Assert.ThrowsException<ArgumentException>(() => this.CreateBackup(staging: this.cache.Folder));
            Assert.ThrowsException<ArgumentException>(() => this.CreateBackup(store: new LocalDirectoryBackupStore(Path.Combine(this.cache.Root, "Backups"))));
            Assert.ThrowsException<ArgumentException>(() => this.CreateBackup(store: new LocalDirectoryBackupStore(Path.Combine(this.StagingFolder, "Backups"))));
        }

        [TestMethod]
        public void Constructor_MissingOrOutOfRangeSettings_Throw()
        {
            Assert.ThrowsException<ArgumentNullException>(() => new DatabentoCacheBackup(null));
            Assert.ThrowsException<ArgumentNullException>(() => this.CreateBackup(change: options => options.CacheRoot = null));
            Assert.ThrowsException<ArgumentException>(() => this.CreateBackup(change: options => options.StagingFolder = string.Empty));
            Assert.ThrowsException<ArgumentException>(() => this.CreateBackup(change: options => options.Store = null));
            Assert.ThrowsException<ArgumentException>(() => this.CreateBackup(change: options => options.Retention = null));
            Assert.ThrowsException<ArgumentException>(() => this.CreateBackup(change: options => options.Clock = null));
            Assert.ThrowsException<ArgumentOutOfRangeException>(() => this.CreateBackup(change: options => options.MaxBackupDayFiles = -1));
            Assert.ThrowsException<ArgumentOutOfRangeException>(() => this.CreateBackup(change: options => options.MaxTarBytes = -1));
        }

        [TestMethod]
        public async Task Constructor_OptionsChangedAfter_AreNotSeen()
        {
            this.WriteCacheFiles();
            CacheBackupOptions options = this.CreateOptions(BackupRetention.KeepLast(5), 10_000, null, this.StagingFolder);
            DatabentoCacheBackup backup = new(options);
            options.MaxBackupDayFiles = 0;

            CacheBackupReport report = await backup.BackUpAsync();

            Assert.AreEqual(Name, report.Name);
        }

        [TestMethod]
        public async Task BackUp_Progress_TellsEachStepByTheCachesBytes()
        {
            this.WriteCacheFiles();
            long cacheBytes = this.RelativeCacheFiles().Sum(file => new FileInfo(this.CachePath(file)).Length);
            FakeProgress<CacheBackupProgress> progress = new();

            await this.CreateBackup(change: options => options.Progress = progress).BackUpAsync();

            IReadOnlyList<CacheBackupProgress> reports = progress.Reports;
            CacheBackupProgress first = reports[0];
            Assert.AreEqual(CacheBackupPhase.WritingTar, first.Phase);
            Assert.AreEqual(0L, first.BytesDone);
            Assert.AreEqual(2 * cacheBytes, first.PlannedBytes, "the files written, then checked");
            Assert.AreEqual(0.0, first.PercentDone);
            Assert.IsNull(first.EstimatedRemaining);

            CacheBackupProgress checking = reports.First(report => report.Phase == CacheBackupPhase.CheckingTar);
            Assert.AreEqual(cacheBytes, checking.BytesDone, "every file is written");
            Assert.AreEqual(50.0, checking.PercentDone);

            CacheBackupProgress storing = reports[^1];
            Assert.AreEqual(CacheBackupPhase.Storing, storing.Phase);
            Assert.AreEqual(2 * cacheBytes, storing.BytesDone);
            Assert.AreEqual(100.0, storing.PercentDone);
            Assert.AreEqual(1, reports.Count(report => report.Phase == CacheBackupPhase.Storing));
            CollectionAssert.AreEqual(reports.Select(report => report.Phase).Order().ToArray(), reports.Select(report => report.Phase).ToArray(), "the steps in order");
            for(int i = 1; i < reports.Count; ++i)
            {
                Assert.IsTrue(reports[i].PercentDone >= reports[i - 1].PercentDone, Invariant($"report {i} goes back from {reports[i - 1].PercentDone} to {reports[i].PercentDone}"));
            }
        }

        [TestMethod]
        public async Task BackUp_ProgressThatThrows_StillStoresTheBackup()
        {
            this.WriteCacheFiles();
            FakeProgress<CacheBackupProgress> progress = new()
            {
                Failure = new InvalidOperationException("The progress handler failed."),
            };

            CacheBackupReport report = await this.CreateBackup(change: options => options.Progress = progress).BackUpAsync();

            Assert.AreEqual(Name, report.Name);
            Assert.IsTrue(progress.Reports.Count >= 3);
            this.AssertStoreHolds(Name);
        }

        [TestMethod]
        public async Task BackUpAsync_StagingFolderThatWasThere_IsKept_EvenEmpty()
        {
            Directory.CreateDirectory(this.StagingFolder);

            await this.CreateBackup().BackUpAsync();

            Assert.IsTrue(Directory.Exists(this.StagingFolder), "a staging folder the run did not create may be the caller's, so it stays");
            Assert.AreEqual(0, Directory.GetFileSystemEntries(this.StagingFolder).Length, "the staged tar is gone");
        }

        [TestMethod]
        public async Task BackUpAsync_StagingFolderItCreated_LeftWithAFile_IsReported()
        {
            // a file put there while the run went on, as one another program holds would stay
            FakeBackupStore store = new(new LocalDirectoryBackupStore(this.StoreFolder))
            {
                Putting = () => File.WriteAllBytes(Path.Combine(this.StagingFolder, "held.bin"), new byte[] { 1, 2, 3 }),
            };

            CacheBackupReport report = await this.CreateBackup(store: store).BackUpAsync();

            Assert.IsNotNull(report.StagingFolderLeft);
            Assert.AreEqual(Path.GetFullPath(this.StagingFolder), report.StagingFolderLeft.Path);
            Assert.AreEqual(1, report.StagingFolderLeft.FileCount);
            Assert.AreEqual(3L, report.StagingFolderLeft.TotalBytes);
        }

        [TestMethod]
        public async Task BackUpAsync_StagingFolderHoldingAnotherFile_IsKept()
        {
            Directory.CreateDirectory(this.StagingFolder);
            string other = Path.Combine(this.StagingFolder, "notes.txt");
            File.WriteAllText(other, "someone else's");

            await this.CreateBackup().BackUpAsync();

            Assert.IsTrue(File.Exists(other), "a staging folder is deleted only when the run leaves it empty");
        }

        [TestMethod]
        public async Task BackUp_LimitTheCacheFitsUnder_IsTheTarWrittenWithoutALimit()
        {
            this.WriteCacheFiles();
            await this.CreateBackup().BackUpAsync();
            string limitedStoreFolder = Path.Combine(this.cache.Folder, "LimitedBackups");

            CacheBackupReport report = await this.CreateBackup(store: new LocalDirectoryBackupStore(limitedStoreFolder), change: options => options.MaxTarBytes = 1024 * 1024).BackUpAsync();

            Assert.AreEqual(1, report.PartCount);
            CollectionAssert.AreEquivalent(new[] { Name + ".tar", Name + ".tar.sha256" }, Directory.GetFiles(limitedStoreFolder).Select(Path.GetFileName).ToArray());
            List<KeyValuePair<string, byte[]>> unlimitedEntries = BackupTarTestFiles.ReadEntries(this.BackupTar);
            List<KeyValuePair<string, byte[]>> limitedEntries = BackupTarTestFiles.ReadEntries(Path.Combine(limitedStoreFolder, Name + ".tar"));

            // the tars differ only in the access and change times the PAX headers take from the clock, as two backups without a limit do
            CollectionAssert.AreEqual(unlimitedEntries.Select(entry => entry.Key).ToArray(), limitedEntries.Select(entry => entry.Key).ToArray());
            for(int i = 0; i < unlimitedEntries.Count; ++i)
            {
                CollectionAssert.AreEqual(unlimitedEntries[i].Value, limitedEntries[i].Value, unlimitedEntries[i].Key + ", the manifest included");
            }
        }

        [TestMethod]
        public async Task BackUp_CachePastTheLimit_IsSplitIntoCheckedPartsUnderIt()
        {
            const long MaxTarBytes = 12_000;
            this.WriteLargerCacheFiles();
            string[] cacheFiles = this.RelativeCacheFiles();

            CacheBackupReport report = await this.CreateBackup(change: options => options.MaxTarBytes = MaxTarBytes).BackUpAsync();

            Assert.IsTrue(report.PartCount > 2, Invariant($"{report.PartCount} part(s)"));
            CollectionAssert.AreEquivalent(
                Enumerable.Range(1, report.PartCount)
                    .SelectMany(part => new[] { Path.GetFileName(this.PartPath(part, report.PartCount)), Path.GetFileName(this.PartPath(part, report.PartCount)) + ".sha256" })
                    .ToArray(),
                Directory.GetFiles(this.StoreFolder).Select(Path.GetFileName).ToArray());
            this.AssertStoreHolds(Name);
            List<string> backedUpFiles = new();
            for(int part = 1; part <= report.PartCount; ++part)
            {
                string partPath = this.PartPath(part, report.PartCount);
                byte[] partBytes = File.ReadAllBytes(partPath);
                Assert.IsTrue(partBytes.Length <= MaxTarBytes, Invariant($"part {part} is {partBytes.Length} bytes"));
                Assert.AreEqual(BackupTarTestFiles.Sha256(partBytes) + "  " + Path.GetFileName(partPath) + "\n", File.ReadAllText(partPath + ".sha256"));
                List<KeyValuePair<string, byte[]>> entries = BackupTarTestFiles.ReadEntries(partPath);
                Assert.AreEqual("manifest.json", entries[^1].Key, "each part ends in its manifest");
                BackupManifest manifest = JsonSerializer.Deserialize<BackupManifest>(entries[^1].Value);
                Assert.AreEqual(part, manifest.Part);
                Assert.AreEqual(report.PartCount, manifest.PartCount);
                Assert.AreEqual(BackupTarTestFiles.StartUtc, manifest.RunStartUtc);
                string[] partFiles = entries.Take(entries.Count - 1).Select(entry => entry.Key).ToArray();
                Assert.IsTrue(partFiles.Length > 0, Invariant($"part {part} holds a file"));
                CollectionAssert.AreEqual(partFiles, manifest.Files.Select(file => file.RelativePath).ToArray(), "the part's manifest lists the part's files");
                foreach(KeyValuePair<string, byte[]> entry in entries.Take(entries.Count - 1))
                {
                    CollectionAssert.AreEqual(File.ReadAllBytes(this.CachePath(entry.Key)), entry.Value, entry.Key);
                }

                backedUpFiles.AddRange(partFiles);
            }

            CollectionAssert.AreEqual(cacheFiles, backedUpFiles, "every file once, in order, none split");
            Assert.AreEqual(cacheFiles.Length, report.FileCount);
            Assert.AreEqual(cacheFiles.Sum(file => new FileInfo(this.CachePath(file)).Length), report.TotalBytes);
            Assert.IsFalse(Directory.Exists(this.StagingFolder), "every staged part is gone");
        }

        [TestMethod]
        public async Task BackUp_LongAndNonAsciiNames_StayUnderTheLimit()
        {
            // names past 100 bytes take a PAX path record, and each non-ASCII character escapes to 6 bytes in the manifest
            const long MaxTarBytes = 14_000;
            string longFolder = "OPRA.PILLAR/cbbo-1m/2026/10/" + new string('\u00e9', 60);
            for(int day = 1; day <= 6; ++day)
            {
                this.WriteCacheFile(Invariant($"{longFolder}/{new string('\u00fc', 40)}_{day:00}.dbn.zst"), Enumerable.Range(0, 3_000).Select(i => (byte)(i * day)).ToArray());
            }

            CacheBackupReport report = await this.CreateBackup(change: options => options.MaxTarBytes = MaxTarBytes).BackUpAsync();

            Assert.IsTrue(report.PartCount > 1);
            for(int part = 1; part <= report.PartCount; ++part)
            {
                long partBytes = new FileInfo(this.PartPath(part, report.PartCount)).Length;
                Assert.IsTrue(partBytes <= MaxTarBytes, Invariant($"part {part} is {partBytes} bytes"));
            }

            Assert.AreEqual(this.RelativeCacheFiles().Length, report.FileCount);
        }

        [TestMethod]
        public async Task BackUp_SplitThenRestored_GivesBackTheCache()
        {
            this.WriteLargerCacheFiles();
            Dictionary<string, byte[]> backedUp = this.RelativeCacheFiles().ToDictionary(file => file, file => File.ReadAllBytes(this.CachePath(file)));
            CacheBackupReport report = await this.CreateBackup(change: options => options.MaxTarBytes = 12_000).BackUpAsync();
            Assert.IsTrue(report.PartCount > 1);
            Directory.Delete(this.cache.Root, recursive: true);

            CacheRestoreReport restored = await new DatabentoCacheRestore(new CacheRestoreOptions
            {
                CacheRoot = this.cache.Root,
                Store = new LocalDirectoryBackupStore(this.StoreFolder),
                StagingFolder = this.StagingFolder,
            }).RestoreAsync(Name);

            Assert.AreEqual(backedUp.Count, restored.FileCount);
            CollectionAssert.AreEqual(backedUp.Keys.ToArray(), this.RelativeCacheFiles());
            foreach(KeyValuePair<string, byte[]> file in backedUp)
            {
                CollectionAssert.AreEqual(file.Value, File.ReadAllBytes(this.CachePath(file.Key)), file.Key);
            }
        }

        [TestMethod]
        public async Task BackUp_FileTooLargeForAPartOfItsOwn_IsRefusedBeforeWritingAndLeavesTheStore()
        {
            this.WriteFakeBackup("20261101T000000");
            this.WriteCacheFiles();
            this.WriteCacheFile(FullFile, new byte[20_000]);

            InvalidOperationException refusal = await Assert.ThrowsExceptionAsync<InvalidOperationException>(
                () => this.CreateBackup(retention: BackupRetention.KeepLast(1), change: options => options.MaxTarBytes = 12_000).BackUpAsync());

            StringAssert.Contains(refusal.Message, FullFile);
            StringAssert.Contains(refusal.Message, "MaxTarBytes");
            this.AssertStoreHolds("20261101T000000");
            Assert.IsFalse(Directory.Exists(this.StagingFolder), "nothing was staged");
        }

        [TestMethod]
        public async Task BackUp_SplitIntoAStoreOfOneTar_ThrowsNotSupportedAndLeavesTheStore()
        {
            this.WriteFakeBackup("20261101T000000");
            this.WriteLargerCacheFiles();
            FakeOneTarBackupStore store = new(new LocalDirectoryBackupStore(this.StoreFolder));

            await Assert.ThrowsExceptionAsync<NotSupportedException>(
                () => this.CreateBackup(retention: BackupRetention.KeepLast(1), store: store, change: options => options.MaxTarBytes = 12_000).BackUpAsync());

            this.AssertStoreHolds("20261101T000000");
            Assert.IsFalse(Directory.Exists(this.StagingFolder), "every staged part is deleted");
        }

        [TestMethod]
        public async Task BackUp_IntoAStoreWrittenBeforeParts_IsPutAndRestores()
        {
            this.WriteCacheFiles();
            Dictionary<string, byte[]> backedUp = this.RelativeCacheFiles().ToDictionary(file => file, file => File.ReadAllBytes(this.CachePath(file)));
            FakeOneTarBackupStore store = new(new LocalDirectoryBackupStore(this.StoreFolder));

            CacheBackupReport report = await this.CreateBackup(store: store).BackUpAsync();
            Directory.Delete(this.cache.Root, recursive: true);
            await new DatabentoCacheRestore(new CacheRestoreOptions
            {
                CacheRoot = this.cache.Root,
                Store = store,
                StagingFolder = this.StagingFolder,
            }).RestoreAsync(Name);

            Assert.AreEqual(1, report.PartCount);
            Assert.IsTrue(File.Exists(this.BackupTar));
            CollectionAssert.AreEqual(backedUp.Keys.ToArray(), this.RelativeCacheFiles());
        }

        [TestMethod]
        public async Task BackUp_RetentionOverSplitBackups_DeletesEveryPartOfThem()
        {
            this.WriteFakeSplitBackup("20261101T000000", 3);
            this.WriteFakeSplitBackup("20261102T000000", 2);
            this.WriteCacheFiles();

            CacheBackupReport report = await this.CreateBackup(retention: BackupRetention.KeepLast(2)).BackUpAsync();

            Assert.AreEqual(1, report.OldBackupsDeleted, "a backup counts once, whatever its parts");
            CollectionAssert.AreEquivalent(
                new[]
                {
                    "20261102T000000.part001of002.tar", "20261102T000000.part001of002.tar.sha256", "20261102T000000.part002of002.tar", "20261102T000000.part002of002.tar.sha256",
                    Name + ".tar", Name + ".tar.sha256",
                },
                Directory.GetFiles(this.StoreFolder).Select(Path.GetFileName).ToArray());
        }

        [TestMethod]
        public async Task BackUp_ProgressOfASplitBackup_NeverGoesBackAndEndsAtTheWhole()
        {
            this.WriteLargerCacheFiles();
            long cacheBytes = this.RelativeCacheFiles().Sum(file => new FileInfo(this.CachePath(file)).Length);
            FakeProgress<CacheBackupProgress> progress = new();

            await this.CreateBackup(change: options =>
            {
                options.MaxTarBytes = 12_000;
                options.Progress = progress;
            }).BackUpAsync();

            IReadOnlyList<CacheBackupProgress> reports = progress.Reports;
            Assert.AreEqual(cacheBytes, reports.First(report => report.Phase == CacheBackupPhase.CheckingTar).BytesDone, "every part is written before any is checked");
            Assert.AreEqual(100.0, reports[^1].PercentDone);
            for(int i = 1; i < reports.Count; ++i)
            {
                Assert.IsTrue(reports[i].PercentDone >= reports[i - 1].PercentDone, Invariant($"report {i} goes back from {reports[i - 1].PercentDone} to {reports[i].PercentDone}"));
            }
        }

        private DatabentoCacheBackup CreateBackup(
            BackupRetention retention = null,
            int maxBackupDayFiles = 10_000,
            IBackupStore store = null,
            string staging = null,
            Action<CacheBackupOptions> change = null)
        {
            CacheBackupOptions options = this.CreateOptions(retention ?? BackupRetention.KeepLast(5), maxBackupDayFiles, store, staging ?? this.StagingFolder);
            change?.Invoke(options);
            return new DatabentoCacheBackup(options);
        }

        private CacheBackupOptions CreateOptions(BackupRetention retention, int maxBackupDayFiles, IBackupStore store, string staging)
        {
            return new CacheBackupOptions
            {
                CacheRoot = this.cache.Root,
                Store = store ?? new LocalDirectoryBackupStore(this.StoreFolder),
                StagingFolder = staging,
                Retention = retention,
                MaxBackupDayFiles = maxBackupDayFiles,
                Clock = new FakeTimeProvider(NowUtc),
            };
        }

        private string CachePath(string relativePath)
        {
            return Path.Combine(this.cache.Root, Path.Combine(relativePath.Split('/')));
        }

        private string[] RelativeCacheFiles()
        {
            return Directory.GetFiles(this.cache.Root, "*", SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(this.cache.Root, path).Replace(Path.DirectorySeparatorChar, '/'))
                .Order(StringComparer.Ordinal)
                .ToArray();
        }

        /// <summary>
        /// Fills the cache with an archive file and two day files, beside its metadata.json
        /// </summary>
        private void WriteCacheFiles()
        {
            // an archive file and two day files in their day folders
            this.WriteCacheFile(FullFile, 1, 2, 3);
            this.WriteCacheFile(CallDayFile, 4);
            this.WriteCacheFile(OhlcvDayFile, 5);
        }

        private void WriteCacheFile(string relativePath, params byte[] bytes)
        {
            string path = this.CachePath(relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, bytes);
        }

        /// <summary>
        /// Fills the cache with files of a few thousand bytes each, beside its metadata.json, so a limit of a few times that splits the backup
        /// </summary>
        private void WriteLargerCacheFiles()
        {
            for(int day = 1; day <= 8; ++day)
            {
                byte[] dayFileBytes = Enumerable.Range(0, 2_500 + (day * 100)).Select(i => (byte)(i * day)).ToArray();
                this.WriteCacheFile(Invariant($"OPRA.PILLAR/cbbo-1m/2026/10/{day:00}/SPXW%20%20261016C06600000_2026-10-{day:00}.UTC.dbn.zst"), dayFileBytes);
            }
        }

        private string PartPath(int part, int partCount)
        {
            return Path.Combine(this.StoreFolder, Invariant($"{Name}.part{part:000}of{partCount:000}.tar"));
        }

        /// <summary>
        /// Puts a stand-in split backup into the store's folder, as the local store keeps one
        /// </summary>
        private void WriteFakeSplitBackup(string name, int partCount)
        {
            Directory.CreateDirectory(this.StoreFolder);
            for(int part = 1; part <= partCount; ++part)
            {
                File.WriteAllBytes(Path.Combine(this.StoreFolder, Invariant($"{name}.part{part:000}of{partCount:000}.tar")), new byte[] { 1 });
                File.WriteAllText(Path.Combine(this.StoreFolder, Invariant($"{name}.part{part:000}of{partCount:000}.tar.sha256")), "00");
            }
        }

        /// <summary>
        /// Puts a stand-in backup into the store's folder, as the local store keeps one
        /// </summary>
        private void WriteFakeBackup(string name)
        {
            Directory.CreateDirectory(this.StoreFolder);
            File.WriteAllBytes(Path.Combine(this.StoreFolder, name + ".tar"), new byte[] { 1 });
            File.WriteAllText(Path.Combine(this.StoreFolder, name + ".tar.sha256"), "00");
        }

        private void AssertStoreHolds(params string[] backups)
        {
            CollectionAssert.AreEqual(backups, new LocalDirectoryBackupStore(this.StoreFolder).ListAsync().GetAwaiter().GetResult().ToArray());
        }
    }
}
