// Ignore Spelling: Cbbo

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.Caching.UnitTests.Archive;
using Databento.CSharpApiClient.Caching.UnitTests.Verify;
using Databento.CSharpApiClient.DataModel;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests.Info
{
    [TestClass]
    public sealed class DatabentoCacheInfoTests
    {
        private const string Call = "SPXW  261016C06600000";

        private const string Put = "SPXW  261016P06600000";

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

        [TestMethod]
        public async Task ReadAsync_DayFilesAndArchive_CountsEachSymbolDayOnce()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5);
            this.cache.SaveCbbo(Call, Day.AddDays(2), 6600.5);
            this.cache.WriteCbboFile(
                ArchiveTestRecords.BuiltUtc,
                0,
                DatabentoCacheVerifierTests.CbboArchiveDay(Call, Day, 2),
                DatabentoCacheVerifierTests.CbboArchiveDay(Put, Day.AddDays(-1), 2));
            this.cache.WriteJsonDayFile(Put, Day);
            File.WriteAllBytes(Path.Combine(this.cache.CbboDirectory, "left.tmp"), new byte[] { 1 });

            CacheInfoReport report = await DatabentoCacheInfo.ReadAsync(this.cache.Root);

            Assert.IsTrue(report.HasMetadata);
            Assert.AreEqual(CacheMetadata.UtcCutoff, report.DayCutoff);
            CacheSchemaInfo schema = report.Schemas.Single();
            Assert.AreEqual(CacheFixture.Opra, schema.Dataset);
            Assert.AreEqual(CacheFixture.Cbbo, schema.Schema);
            Assert.AreEqual(2, schema.DayFileCount);
            Assert.AreEqual(1, schema.ArchiveFileCount);
            CollectionAssert.AreEqual(new[] { ArchiveFormat.Parquet }, schema.ArchiveFormats.ToArray());
            Assert.AreEqual(2, schema.SymbolCount);
            Assert.AreEqual(3, schema.SymbolDayCount, "the call's day in both a day file and the archive counts once");
            Assert.AreEqual(new DateOnly(2026, 10, 15), schema.FirstDay);
            Assert.AreEqual(new DateOnly(2026, 10, 18), schema.LastDay);
            Assert.AreEqual(1, schema.LegacyFileCount);
            Assert.AreEqual(1, schema.TemporaryFileCount);
            Assert.IsTrue(schema.DayFileBytes > 0 && schema.ArchiveFileBytes > 0);
            Assert.IsNull(report.Backups);
        }

        [TestMethod]
        public async Task ReadAsync_ArchiveFileWhoseIndexCannotBeRead_IsListed_AndItsDaysLeftOut()
        {
            string path = this.cache.WriteCbboFile(ArchiveTestRecords.BuiltUtc, 0, DatabentoCacheVerifierTests.CbboArchiveDay(Put, Day, 2));
            File.WriteAllBytes(path, new byte[] { 1, 2, 3 });

            CacheInfoReport report = await DatabentoCacheInfo.ReadAsync(this.cache.Root);

            CacheSchemaInfo schema = report.Schemas.Single();
            StringAssert.StartsWith(schema.UnreadableArchiveFiles.Single(), Path.GetRelativePath(this.cache.Root, path));
            Assert.AreEqual(0, schema.SymbolDayCount);
        }

        [TestMethod]
        public async Task ReadAsync_RestoreAndLocks_AreReported()
        {
            CacheRestoreMarker.Write(this.cache.Root, "20261101T000000", new DateTime(2026, 11, 2, 3, 4, 5, DateTimeKind.Utc));
            using(CacheRootLock.Take(this.cache.Root, "the test"))
            {
                CacheInfoReport report = await DatabentoCacheInfo.ReadAsync(this.cache.Root);

                StringAssert.Contains(report.RestoreMarkerText, "backup 20261101T000000");
                Assert.IsTrue(report.CacheLockFileExists);
                Assert.IsFalse(report.OwnerLockFileExists);
            }
        }

        [TestMethod]
        public async Task ReadAsync_NoMetadata_ListsNoSchemas()
        {
            string emptyRoot = Path.Combine(this.cache.Folder, "Empty");
            Directory.CreateDirectory(emptyRoot);

            CacheInfoReport report = await DatabentoCacheInfo.ReadAsync(emptyRoot);

            Assert.IsFalse(report.HasMetadata);
            Assert.IsNull(report.MetadataError);
            Assert.AreEqual(0, report.Schemas.Count);
        }

        [TestMethod]
        public async Task ReadAsync_MetadataOfANewerVersion_IsReportedNotThrown()
        {
            File.WriteAllText(Path.Combine(this.cache.Root, CacheMetadata.FileName), "{\"formatVersion\": 99, \"dayCutoff\": \"UTC\"}");

            CacheInfoReport report = await DatabentoCacheInfo.ReadAsync(this.cache.Root);

            Assert.IsFalse(report.HasMetadata);
            Assert.IsNotNull(report.MetadataError);
        }

        [TestMethod]
        public async Task ReadAsync_BackupStore_ListsEachBackupWithItsStartAndSize()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5);
            LocalDirectoryBackupStore store = new(Path.Combine(this.cache.Folder, "Backups"));
            CacheBackupReport backup = await new DatabentoCacheBackup(new CacheBackupOptions
            {
                CacheRoot = this.cache.Root,
                Store = store,
                StagingFolder = Path.Combine(this.cache.Folder, "Staging"),
            }).BackUpAsync();

            CacheInfoReport report = await DatabentoCacheInfo.ReadAsync(this.cache.Root, store);

            CacheBackupInfo listed = report.Backups.Single();
            Assert.AreEqual(backup.Name, listed.Name);
            Assert.AreEqual(DateTimeKind.Utc, listed.StartUtc.Value.Kind);
            Assert.AreEqual(backup.Name, listed.StartUtc.Value.ToString("yyyyMMdd'T'HHmmss", System.Globalization.CultureInfo.InvariantCulture));
            Assert.IsTrue(listed.TarBytes > 0);
            Assert.AreEqual(1, listed.PartCount);
        }

        [TestMethod]
        public async Task ReadAsync_SplitBackup_ListsItOnceWithItsPartsTogether()
        {
            const string Name = "20261119T021530";
            string storeFolder = Path.Combine(this.cache.Folder, "Backups");
            Directory.CreateDirectory(storeFolder);
            File.WriteAllBytes(Path.Combine(storeFolder, Name + ".part001of002.tar"), new byte[3]);
            File.WriteAllText(Path.Combine(storeFolder, Name + ".part001of002.tar.sha256"), "00");
            File.WriteAllBytes(Path.Combine(storeFolder, Name + ".part002of002.tar"), new byte[5]);
            File.WriteAllText(Path.Combine(storeFolder, Name + ".part002of002.tar.sha256"), "00");

            CacheInfoReport report = await DatabentoCacheInfo.ReadAsync(this.cache.Root, new LocalDirectoryBackupStore(storeFolder));

            CacheBackupInfo listed = report.Backups.Single();
            Assert.AreEqual(Name, listed.Name);
            Assert.AreEqual(2, listed.PartCount);
            Assert.AreEqual(8L, listed.TarBytes, "the parts' bytes together");
        }

        [TestMethod]
        public async Task ReadAsync_MissingRoot_Throws()
        {
            await Assert.ThrowsExceptionAsync<DirectoryNotFoundException>(() => DatabentoCacheInfo.ReadAsync(Path.Combine(this.cache.Folder, "None")));
            await Assert.ThrowsExceptionAsync<ArgumentException>(() => DatabentoCacheInfo.ReadAsync(string.Empty));
        }

        [TestMethod]
        public async Task ReadAsync_Progress_TellsEachMonthFolder_AndEachSchemaOnceAsItsLastFolderIsRead()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5);
            this.cache.SaveCbbo(Call, Day.AddMonths(-1), 6600.5);
            this.cache.SaveDayFile(CacheFixture.Opra, Schema.ConsolidatedBBO1Sec, Put, Day, CacheFixture.CbboRecord(Day, 6600.5, 0));
            RecordingProgress<CacheInfoProgress> progress = new();

            CacheInfoReport report = await DatabentoCacheInfo.ReadAsync(this.cache.Root, null, progress);

            Assert.AreEqual(2, report.Schemas.Count);
            Assert.AreEqual(3, progress.Reports.Count, "one report a month folder");
            for(int i = 0; i < progress.Reports.Count; i++)
            {
                Assert.AreEqual(i + 1, progress.Reports[i].FoldersRead);
                Assert.AreEqual(3, progress.Reports[i].PlannedFolders);
                Assert.IsFalse(string.IsNullOrEmpty(progress.Reports[i].RelativeDirectory));
                Assert.IsFalse(Path.IsPathRooted(progress.Reports[i].RelativeDirectory));
            }

            CacheSchemaInfo[] completed = progress.Reports.Where(p => p.CompletedSchema != null).Select(p => p.CompletedSchema).ToArray();
            CollectionAssert.AreEqual(report.Schemas.ToArray(), completed, "each schema once, in the report's order");
            CollectionAssert.AreEqual(
                new[] { null, "cbbo-1m 2", "cbbo-1s 1" },
                progress.CompletedAsTold,
                "the minute schema completes at its second month, with both counted as told, the second schema at the last folder");
        }

        [TestMethod]
        public async Task ReadAsync_ProgressThatThrows_LosesItsReports_AndTheReadGoesOn()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5);

            CacheInfoReport report = await DatabentoCacheInfo.ReadAsync(this.cache.Root, null, new ThrowingProgress());

            Assert.AreEqual(1, report.Schemas.Single().SymbolDayCount);
        }

        [TestMethod]
        public async Task ReadAsync_Progress_NoMetadata_TellsNothing()
        {
            File.Delete(Path.Combine(this.cache.Root, "metadata.json"));
            RecordingProgress<CacheInfoProgress> progress = new();

            CacheInfoReport report = await DatabentoCacheInfo.ReadAsync(this.cache.Root, null, progress);

            Assert.IsFalse(report.HasMetadata);
            Assert.AreEqual(0, progress.Reports.Count);
        }

        [TestMethod]
        public async Task ReadAsync_Progress_Canceled_Throws_AndReadsNoFurtherFolder()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5);
            this.cache.SaveCbbo(Call, Day.AddMonths(-1), 6600.5);
            using(CancellationTokenSource cancellation = new())
            {
                CancelingProgress progress = new(cancellation);

                await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => DatabentoCacheInfo.ReadAsync(this.cache.Root, null, progress, cancellation.Token));

                Assert.AreEqual(1, progress.Count);
            }
        }

        /// <summary>
        /// Keeps every report, told synchronously, as the run tells them
        /// </summary>
        private sealed class RecordingProgress<T> : IProgress<T>
        {
            public List<T> Reports { get; } = new();

            /// <summary>
            /// Gets each report's completed schema and symbol-day count as they were when told, <c>null</c> for none
            /// </summary>
            public List<string> CompletedAsTold { get; } = new();

            public void Report(T value)
            {
                this.Reports.Add(value);
                CacheSchemaInfo completed = (value as CacheInfoProgress)?.CompletedSchema;
                this.CompletedAsTold.Add(completed == null ? null : Invariant($"{completed.Schema} {completed.SymbolDayCount}"));
            }
        }

        /// <summary>
        /// Throws on every report
        /// </summary>
        private sealed class ThrowingProgress : IProgress<CacheInfoProgress>
        {
            public void Report(CacheInfoProgress value)
            {
                throw new InvalidOperationException("The handler failed.");
            }
        }

        /// <summary>
        /// Cancels the run at its first report
        /// </summary>
        private sealed class CancelingProgress : IProgress<CacheInfoProgress>
        {
            private readonly CancellationTokenSource cancellation;

            public CancelingProgress(CancellationTokenSource cancellation)
            {
                this.cancellation = cancellation;
            }

            public int Count { get; private set; }

            public void Report(CacheInfoProgress value)
            {
                this.Count++;
                this.cancellation.Cancel();
            }
        }
    }
}
