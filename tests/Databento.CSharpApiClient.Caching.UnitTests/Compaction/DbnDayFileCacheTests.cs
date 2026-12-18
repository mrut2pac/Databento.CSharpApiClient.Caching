// Ignore Spelling: Mbp dbnday

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Archive.DbnPack;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.Caching.UnitTests.Archive;
using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests
{
    /// <summary>
    /// The order-book day files across the cache's runs: compacted into a month's DbnPack, whose blocks are the day file's, or Parquet; written back as <c>.dbnday</c> by an unpack;
    /// checked by verify
    /// </summary>
    [TestClass]
    public sealed class DbnDayFileCacheTests
    {
        private const string Future = "ESZ6";

        private static readonly DateTime October16 = new(2026, 10, 16);

        private static readonly DateTime NowUtc = new(2026, 11, 19, 2, 15, 30, DateTimeKind.Utc);

        private CacheFixture cache;

        private string MonthDirectory => this.cache.MonthDirectory(Datasets.GlbxMdp3, Schema.Mbp10, 2026, 10);

        private string DayPath => DayFileName.GetPath(this.MonthDirectory, Future, October16, CacheMetadata.UtcCutoff, DbnDayFile.Extension);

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
        public async Task Compact_DbnPackMonthOfADbnDayFile_AbsorbsItAndHoldsItsBlocksAsTheyAre()
        {
            Mbp10RecordDbn[] records = Mbp10ReceivedAt(0.1, 0.2, 13.5, 13.4, 23.9);
            await this.SaveDayAsync(records);
            DbnPackDay dayFileBlocks;
            using(DbnPackReader dayFile = await DbnPackReader.OpenAsync(this.DayPath, CancellationToken.None))
            {
                dayFileBlocks = await dayFile.ReadDayAsync(Future, 16, CancellationToken.None);
            }

            ArchiveCompactionReport report = await this.CompactAsync(ArchiveFormat.DbnPack);

            Assert.AreEqual(0, report.FailedGroups.Count, string.Join(Environment.NewLine, report.FailedGroups.Select(failure => failure.Exception.ToString())));
            Assert.AreEqual(1L, report.DayFilesAbsorbed);
            Assert.IsFalse(File.Exists(this.DayPath));
            string archivePath = ArchiveFileName.ListArchiveFiles(this.MonthDirectory).Single();
            using(DbnPackReader archive = await DbnPackReader.OpenAsync(archivePath, CancellationToken.None))
            {
                DbnPackDay archived = await archive.ReadDayAsync(Future, 16, CancellationToken.None);
                CollectionAssert.AreEqual(dayFileBlocks.HeaderBlock.ToArray(), archived.HeaderBlock.ToArray());
                CollectionAssert.AreEqual(
                    dayFileBlocks.Slices.Select(slice => (slice.SliceNumber, slice.RecordCount, slice.HoldsEarlierRecords)).ToArray(),
                    archived.Slices.Select(slice => (slice.SliceNumber, slice.RecordCount, slice.HoldsEarlierRecords)).ToArray());
                for(int i = 0; i < dayFileBlocks.Slices.Count; ++i)
                {
                    CollectionAssert.AreEqual(dayFileBlocks.Slices[i].Block.ToArray(), archived.Slices[i].Block.ToArray(), Invariant($"slice {i}"));
                }
            }

            await this.AssertArchiveServesAsync(archivePath, records);
        }

        [TestMethod]
        public async Task Compact_ParquetMonthOfADbnDayFile_AbsorbsItAndServesItsRecords()
        {
            Mbp10RecordDbn[] records = Mbp10ReceivedAt(0.1, 13.5, 13.4, 23.9);
            await this.SaveDayAsync(records);

            ArchiveCompactionReport report = await this.CompactAsync(ArchiveFormat.Parquet);

            Assert.AreEqual(0, report.FailedGroups.Count, string.Join(Environment.NewLine, report.FailedGroups.Select(failure => failure.Exception.ToString())));
            Assert.AreEqual(1L, report.DayFilesAbsorbed);
            Assert.IsFalse(File.Exists(this.DayPath));
            await this.AssertArchiveServesAsync(ArchiveFileName.ListArchiveFiles(this.MonthDirectory).Single(), records);
        }

        [TestMethod]
        [DataRow(ArchiveFormat.DbnPack)]
        [DataRow(ArchiveFormat.Parquet)]
        public async Task Unpack_OrderBookMonth_WritesBackADbnDayFile(ArchiveFormat format)
        {
            Mbp10RecordDbn[] records = Mbp10ReceivedAt(0.1, 13.5, 13.4, 23.9);
            await this.SaveDayAsync(records);
            byte[] dayFileBytes = await File.ReadAllBytesAsync(this.DayPath);
            await this.CompactAsync(format);

            ArchiveUnpackReport report = await new DatabentoArchiveUnpacker(new ArchiveUnpackerOptions { CacheRoot = this.cache.Root }).UnpackAsync();

            Assert.AreEqual(0, report.FailedGroups.Count);
            Assert.AreEqual(1L, report.DayFilesWritten);
            CollectionAssert.AreEqual(new[] { this.DayPath }, this.cache.DayFiles(this.MonthDirectory));
            CollectionAssert.AreEqual(dayFileBytes, await File.ReadAllBytesAsync(this.DayPath), "the same day file, byte for byte");
            Assert.AreEqual(new FileInfo(this.DayPath).Length, report.DayFileBytes);
        }

        [TestMethod]
        public async Task Unpack_DryRunOfAnOrderBookMonth_MeasuresTheDbnDayFileItWouldWrite()
        {
            await this.SaveDayAsync(Mbp10ReceivedAt(0.1, 13.5));
            long dayFileLength = new FileInfo(this.DayPath).Length;
            await this.CompactAsync(ArchiveFormat.DbnPack);

            ArchiveUnpackReport report = await new DatabentoArchiveUnpacker(new ArchiveUnpackerOptions { CacheRoot = this.cache.Root, DryRun = true }).UnpackAsync();

            Assert.AreEqual(dayFileLength, report.DayFileBytes);
            Assert.AreEqual(0, this.cache.DayFiles(this.MonthDirectory).Length);
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task Verify_DbnDayFile_ChecksItClean(bool countsOnly)
        {
            await this.SaveDayAsync(Mbp10ReceivedAt(0.1, 13.5, 13.4));

            CacheVerifyReport report = await new DatabentoCacheVerifier(new CacheVerifierOptions { CacheRoot = this.cache.Root, CountsOnly = countsOnly }).VerifyAsync();

            Assert.IsTrue(report.IsClean, string.Join(Environment.NewLine, report.Failures.Select(failure => failure.RelativePath + ": " + failure.Error)));
            Assert.AreEqual(1, report.DayFilesChecked);
            Assert.AreEqual(countsOnly ? 0 : 3, report.RecordsChecked);
        }

        [TestMethod]
        public async Task Verify_DbnDayFileHoldingARecordBeforeTheDay_IsReported()
        {
            await this.SaveDayAsync(Mbp10ReceivedAt(-1, 13.5));

            CacheVerifyReport report = await new DatabentoCacheVerifier(new CacheVerifierOptions { CacheRoot = this.cache.Root }).VerifyAsync();

            Assert.AreEqual(Path.GetRelativePath(this.cache.Root, this.DayPath), report.Failures.Single().RelativePath);
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task Verify_DbnDayFileThatIsNoPack_IsReported(bool countsOnly)
        {
            await this.SaveDayAsync(Mbp10ReceivedAt(0.1));
            await File.WriteAllBytesAsync(this.DayPath, new byte[64]);

            CacheVerifyReport report = await new DatabentoCacheVerifier(new CacheVerifierOptions { CacheRoot = this.cache.Root, CountsOnly = countsOnly }).VerifyAsync();

            Assert.AreEqual(Path.GetRelativePath(this.cache.Root, this.DayPath), report.Failures.Single().RelativePath);
        }

        [TestMethod]
        public async Task Export_DbnDayFile_WritesItsRecords()
        {
            await this.SaveDayAsync(Mbp10ReceivedAt(0.1, 13.5, 13.4));
            Directory.CreateDirectory(Path.Combine(this.cache.Folder, "Exports"));

            CacheExportReport report = await new DatabentoCacheExport(new CacheExportOptions
            {
                CacheRoot = this.cache.Root,
                ParentDirectory = Path.Combine(this.cache.Folder, "Exports"),
                Clock = new FakeTimeProvider(NowUtc),
            }).ExportAsync();

            Assert.AreEqual(0, report.LeftOutFiles.Count);
            Assert.AreEqual(1L, report.SymbolDaysWritten);
            Assert.AreEqual(3L, report.RowsWritten);
            Assert.IsTrue(File.Exists(this.DayPath), "an export leaves the cache as it is");
        }

        /// <summary>
        /// Gets fully populated 10-level records of October 16, received the given hours into the day
        /// </summary>
        private static Mbp10RecordDbn[] Mbp10ReceivedAt(params double[] hours)
        {
            Mbp10RecordDbn[] records = Enumerable.Range(1, hours.Length).Select(ArchiveTestRecords.CreateFullyPopulated<Mbp10RecordDbn>).ToArray();
            for(int i = 0; i < records.Length; ++i)
            {
                records[i].TsReceivedUtc = DateTime.SpecifyKind(October16, DateTimeKind.Utc).AddHours(hours[i]);
            }

            return records;
        }

        private async Task SaveDayAsync(Mbp10RecordDbn[] records)
        {
            CacheMetadata.EnsureCreated(this.cache.Root);
            Assert.IsTrue(await DayFile.WriteAsync(this.DayPath, DayFileFormats.Mbp10, Datasets.GlbxMdp3, Future, October16, records, overwrite: false, CancellationToken.None));
        }

        private async Task AssertArchiveServesAsync(string archivePath, Mbp10RecordDbn[] expected)
        {
            IArchiveFileReader<Mbp10RecordDbn> reader = await ArchiveFileOpener.OpenAsync(archivePath, DayFileFormats.Mbp10);
            await using(reader)
            {
                ArchiveTestRecords.AssertSameValues<IMbp10Record>(expected, await reader.ReadSymbolDayAsync(Future, October16), Future);
            }
        }

        private Task<ArchiveCompactionReport> CompactAsync(ArchiveFormat format)
        {
            ArchiveCompactorOptions options = this.cache.CreateOptions(new FakeTimeProvider(NowUtc));
            options.ArchiveFormat = format;
            return new DatabentoArchiveCompactor(options).CompactAsync();
        }
    }
}
