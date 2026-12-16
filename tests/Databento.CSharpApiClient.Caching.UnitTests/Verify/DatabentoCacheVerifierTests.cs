// Ignore Spelling: Cbbo

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.Caching.UnitTests.Archive;
using Databento.CSharpApiClient.Caching.UnitTests.Backup;
using Databento.CSharpApiClient.DataModel;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests.Verify
{
    [TestClass]
    public sealed class DatabentoCacheVerifierTests
    {
        private const string Call = "SPXW  261016C06600000";

        private const string Put = "SPXW  261016P06600000";

        private const string SplitBackupName = "20261119T021530";

        /// <summary>
        /// The most bytes of a day file's zstd frame header, which a counts-only run reads: past them a file can be spoiled unseen by such a run
        /// </summary>
        private const int ZstdFrameHeaderLength = 18;

        private static readonly DateTime Day = new(2026, 10, 16);

        private CacheFixture cache;

        [TestInitialize]
        public void Initialize()
        {
            this.cache = new CacheFixture();
        }

        [TestCleanup]
        public void Cleanup()
        {
            this.cache.Dispose();
        }

        /// <summary>
        /// A symbol-day of CBBO records inside the day, as an archive file holds it
        /// </summary>
        internal static ArchiveSymbolDay<ICbboRecord> CbboArchiveDay(string rawSymbol, DateTime date, int recordCount)
        {
            return new ArchiveSymbolDay<ICbboRecord>(rawSymbol, date, Enumerable.Range(0, recordCount).Select(minute => (ICbboRecord)CacheFixture.CbboRecord(date, 6600 + minute, minute)).ToArray());
        }

        [TestMethod]
        public async Task VerifyAsync_DayFilesAndArchive_ReadsEveryRecord_AndFindsNothing()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5, 6601.5);
            this.cache.WriteCbboFile(ArchiveTestRecords.BuiltUtc, 0, CbboArchiveDay(Put, Day, 3), CbboArchiveDay(Call, Day.AddDays(-1), 2));

            CacheVerifyReport report = await this.CreateVerifier().VerifyAsync();

            Assert.IsTrue(report.IsClean);
            Assert.AreEqual(1, report.DayFilesChecked);
            Assert.AreEqual(1, report.ArchiveFilesChecked);
            Assert.AreEqual(3, report.SymbolDaysChecked);
            Assert.AreEqual(7, report.RecordsChecked);
        }

        [TestMethod]
        public async Task VerifyAsync_FullFileAndDelta_AndEmptyDays_ReadClean()
        {
            this.cache.SaveCbbo(Call, Day.AddDays(1));
            this.cache.WriteCbboFile(ArchiveTestRecords.BuiltUtc, 0, CbboArchiveDay(Put, Day, 2), CbboArchiveDay(Call, Day, 0));
            this.cache.WriteCbboFile(ArchiveTestRecords.BuiltUtc, 1, CbboArchiveDay(Put, Day.AddDays(-1), 3));

            CacheVerifyReport report = await this.CreateVerifier(options => options.MaxParallelFolders = 4).VerifyAsync();

            Assert.IsTrue(report.IsClean, string.Join("; ", report.Failures.Select(failure => failure.Error)));
            Assert.AreEqual(1, report.DayFilesChecked);
            Assert.AreEqual(2, report.ArchiveFilesChecked, "the full file and its delta");
            Assert.AreEqual(4, report.SymbolDaysChecked);
            Assert.AreEqual(5, report.RecordsChecked);
        }

        [TestMethod]
        public async Task VerifyAsync_UnreadableDayFile_IsReported_AndTheRunGoesOn()
        {
            string path = this.cache.WriteUnreadableCbbo(Call, Day);
            this.cache.SaveCbbo(Put, Day, 6600.5);

            CacheVerifyReport report = await this.CreateVerifier().VerifyAsync();

            Assert.IsFalse(report.IsClean);
            CacheVerifyFailure failure = report.Failures.Single();
            Assert.AreEqual(CacheVerifyFileKind.DayFile, failure.FileKind);
            Assert.AreEqual(Path.GetRelativePath(this.cache.Root, path), failure.RelativePath);
            Assert.AreEqual(2, report.DayFilesChecked);
            Assert.AreEqual(1, report.SymbolDaysChecked);
            Assert.IsTrue(File.Exists(path), "a verify changes nothing");
        }

        [TestMethod]
        public async Task VerifyAsync_DayFileHoldingAnotherDaysRecords_IsReported()
        {
            this.cache.SaveDayFile(CacheFixture.Opra, CacheFixture.Cbbo, Call, Day, CacheFixture.CbboRecord(Day.AddDays(1), 6600.5, 0));

            CacheVerifyReport report = await this.CreateVerifier().VerifyAsync();

            StringAssert.Contains(report.Failures.Single().Error, "outside 2026-10-16");
        }

        [TestMethod]
        public async Task VerifyAsync_DayFileInAnotherDaysFolder_IsReported()
        {
            string path = this.cache.SaveCbbo(Call, Day, 6600.5);
            string otherDayDirectory = DayFileName.GetDayDirectory(this.cache.CbboDirectory, 17);
            Directory.CreateDirectory(otherDayDirectory);
            File.Move(path, Path.Combine(otherDayDirectory, Path.GetFileName(path)));

            CacheVerifyReport report = await this.CreateVerifier().VerifyAsync();

            StringAssert.Contains(report.Failures.Single().Error, "folder of another day");
        }

        [TestMethod]
        public async Task VerifyAsync_ArchiveFileCutShort_IsReported()
        {
            string path = this.cache.WriteCbboFile(ArchiveTestRecords.BuiltUtc, 0, CbboArchiveDay(Put, Day, 3));
            byte[] fileBytes = File.ReadAllBytes(path);
            File.WriteAllBytes(path, fileBytes.AsSpan(0, fileBytes.Length / 2).ToArray());

            CacheVerifyReport report = await this.CreateVerifier().VerifyAsync();

            CacheVerifyFailure failure = report.Failures.Single();
            Assert.AreEqual(CacheVerifyFileKind.ArchiveFile, failure.FileKind);
            Assert.AreEqual(Path.GetRelativePath(this.cache.Root, path), failure.RelativePath);
        }

        [TestMethod]
        public async Task VerifyAsync_CountsOnly_ReadsHeadersOnly_SoABadBodyPassesAndNoZstdFails()
        {
            string badBody = this.cache.SaveCbbo(Call, Day, 6600.5, 6601.5);
            byte[] fileBytes = File.ReadAllBytes(badBody);
            fileBytes.AsSpan(ZstdFrameHeaderLength).Fill(0xAB);
            File.WriteAllBytes(badBody, fileBytes);
            string noZstd = this.cache.WriteUnreadableCbbo(Put, Day);

            CacheVerifyReport countsOnly = await this.CreateVerifier(options => options.CountsOnly = true).VerifyAsync();
            CacheVerifyReport full = await this.CreateVerifier().VerifyAsync();

            Assert.AreEqual(Path.GetRelativePath(this.cache.Root, noZstd), countsOnly.Failures.Single().RelativePath);
            Assert.AreEqual(0, countsOnly.SymbolDaysChecked);
            Assert.AreEqual(2, full.Failures.Count);
        }

        [TestMethod]
        public async Task VerifyAsync_DaysOutsideTheRange_AreNotRead()
        {
            this.cache.WriteUnreadableCbbo(Call, Day.AddDays(-1));
            this.cache.SaveCbbo(Call, Day, 6600.5);
            this.cache.WriteCbboFile(ArchiveTestRecords.BuiltUtc, 0, CbboArchiveDay(Put, Day, 2), CbboArchiveDay(Put, Day.AddDays(1), 2));

            CacheVerifyReport report = await this.CreateVerifier(options => options.FirstDay = options.LastDay = DateOnly.FromDateTime(Day)).VerifyAsync();

            Assert.IsTrue(report.IsClean);
            Assert.AreEqual(1, report.DayFilesChecked);
            Assert.AreEqual(2, report.SymbolDaysChecked);
        }

        [TestMethod]
        public async Task VerifyAsync_RestoreInProgress_IsRefused()
        {
            CacheRestoreMarker.Write(this.cache.Root, "20261101T000000", DateTime.UtcNow);

            InvalidOperationException refusal = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => this.CreateVerifier().VerifyAsync());

            StringAssert.Contains(refusal.Message, "being restored");
        }

        [TestMethod]
        public async Task VerifyAsync_AnotherRunHoldsTheLock_IsRefused()
        {
            using(CacheRootLock.Take(this.cache.Root, "the test"))
            {
                await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => this.CreateVerifier().VerifyAsync());
            }
        }

        [TestMethod]
        public async Task VerifyAsync_LegacyJsonFiles_AreCountedAsIgnored()
        {
            this.cache.WriteJsonDayFile(Call, Day);
            this.cache.SaveCbbo(Put, Day, 6600.5);

            CacheVerifyReport report = await this.CreateVerifier().VerifyAsync();

            Assert.IsTrue(report.IsClean);
            Assert.AreEqual(1, report.LegacyFilesIgnored);
        }

        [TestMethod]
        public async Task VerifyAsync_Backups_EachIsCheckedAgainstItsSha256()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5);
            string storeFolder = Path.Combine(this.cache.Folder, "Backups");
            LocalDirectoryBackupStore store = new(storeFolder);
            CacheBackupReport backup = await new DatabentoCacheBackup(new CacheBackupOptions
            {
                CacheRoot = this.cache.Root,
                Store = store,
                StagingFolder = Path.Combine(this.cache.Folder, "Staging"),
            }).BackUpAsync();

            CacheVerifyReport clean = await this.CreateVerifier(options => options.BackupStore = store).VerifyAsync();
            string tarPath = Directory.GetFiles(storeFolder, backup.Name + ".tar").Single();
            using(FileStream tarStream = new(tarPath, FileMode.Open, FileAccess.ReadWrite))
            {
                tarStream.Position = tarStream.Length / 2;
                tarStream.WriteByte(0xFF);
            }

            CacheVerifyReport tampered = await this.CreateVerifier(options => options.BackupStore = store).VerifyAsync();

            Assert.IsTrue(clean.IsClean);
            Assert.AreEqual(1, clean.BackupsChecked);
            CacheVerifyFailure failure = tampered.Failures.Single();
            Assert.AreEqual(CacheVerifyFileKind.Backup, failure.FileKind);
            Assert.AreEqual(backup.Name, failure.RelativePath);
        }

        [TestMethod]
        public async Task VerifyAsync_SplitBackup_EachPartIsCheckedAgainstItsSha256()
        {
            string storeFolder = this.PutSplitBackup();
            LocalDirectoryBackupStore store = new(storeFolder);

            CacheVerifyReport clean = await this.CreateVerifier(options => options.BackupStore = store).VerifyAsync();
            File.WriteAllText(Path.Combine(storeFolder, SplitBackupName + ".part002of002.tar.sha256"), new string('0', 64));
            CacheVerifyReport tampered = await this.CreateVerifier(options => options.BackupStore = store).VerifyAsync();

            Assert.IsTrue(clean.IsClean, string.Join("; ", clean.Failures.Select(failure => failure.Error)));
            Assert.AreEqual(1, clean.BackupsChecked, "a backup counts once, whatever its parts");
            CacheVerifyFailure failure = tampered.Failures.Single();
            Assert.AreEqual(SplitBackupName, failure.RelativePath);
            StringAssert.Contains(failure.Error, "part 2");
        }

        [TestMethod]
        public async Task VerifyAsync_SplitBackupMissingItsLastPart_Fails()
        {
            string storeFolder = this.PutSplitBackup();
            File.Delete(Path.Combine(storeFolder, SplitBackupName + ".part002of002.tar"));
            File.Delete(Path.Combine(storeFolder, SplitBackupName + ".part002of002.tar.sha256"));

            CacheVerifyReport report = await this.CreateVerifier(options => options.BackupStore = new LocalDirectoryBackupStore(storeFolder)).VerifyAsync();

            CacheVerifyFailure failure = report.Failures.Single();
            Assert.AreEqual(SplitBackupName, failure.RelativePath);
            StringAssert.Contains(failure.Error, ".part002of002.tar");
        }

        /// <summary>
        /// Puts a backup split in two parts into a store folder, as the local store keeps one
        /// </summary>
        private string PutSplitBackup()
        {
            string storeFolder = Path.Combine(this.cache.Folder, "Backups");
            Directory.CreateDirectory(storeFolder);
            byte[][] parts =
            {
                BackupTarTestFiles.CreatePartTar(new[] { BackupTarTestFiles.Metadata }, 1, 2),
                BackupTarTestFiles.CreatePartTar(new[] { BackupTarTestFiles.Entry("XNAS.ITCH/ohlcv-1d/2026/10/16/SPY_2026-10-16.UTC.dbn.zst", 5) }, 2, 2),
            };
            for(int part = 1; part <= parts.Length; ++part)
            {
                string partPath = Path.Combine(storeFolder, Invariant($"{SplitBackupName}.part{part:000}of{parts.Length:000}.tar"));
                File.WriteAllBytes(partPath, parts[part - 1]);
                File.WriteAllText(partPath + ".sha256", BackupTarTestFiles.Sha256(parts[part - 1]));
            }

            return storeFolder;
        }

        [TestMethod]
        public async Task VerifyAsync_Canceled_ReturnsWhatItFound_AndIsNotClean()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5);
            using(CancellationTokenSource canceled = new())
            {
                canceled.Cancel();

                CacheVerifyReport report = await this.CreateVerifier().VerifyAsync(canceled.Token);

                Assert.IsTrue(report.Canceled);
                Assert.IsFalse(report.IsClean);
            }
        }

        [TestMethod]
        public async Task VerifyAsync_Progress_IsToldEachMonthFolder()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5);
            this.cache.SaveCbbo(Call, Day.AddMonths(1), 6600.5);
            FakeProgress<CacheVerifyProgress> progress = new();

            await this.CreateVerifier(options => options.Progress = progress).VerifyAsync();

            CollectionAssert.AreEqual(new[] { 1, 2 }, progress.Reports.Select(report => report.FoldersChecked).ToArray());
            Assert.IsTrue(progress.Reports.All(report => report.PlannedFolders == 2));
        }

        [TestMethod]
        public void Constructor_InvalidOptions_Throw()
        {
            Assert.ThrowsException<ArgumentNullException>(() => new DatabentoCacheVerifier(null));
            Assert.ThrowsException<ArgumentException>(() => this.CreateVerifier(options => options.CacheRoot = string.Empty));
            Assert.ThrowsException<ArgumentOutOfRangeException>(() => this.CreateVerifier(options => options.MaxParallelFolders = 0));
            Assert.ThrowsException<ArgumentException>(() => this.CreateVerifier(options =>
            {
                options.FirstDay = new DateOnly(2026, 10, 2);
                options.LastDay = new DateOnly(2026, 10, 1);
            }));
        }

        private DatabentoCacheVerifier CreateVerifier(Action<CacheVerifierOptions> change = null)
        {
            CacheVerifierOptions options = new()
            {
                CacheRoot = this.cache.Root,
            };
            change?.Invoke(options);
            return new DatabentoCacheVerifier(options);
        }
    }
}
