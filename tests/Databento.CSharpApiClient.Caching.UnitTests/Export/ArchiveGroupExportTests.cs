// Ignore Spelling: Cbbo

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Archive.Schemas;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.Caching.Export;
using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests.Export
{
    /// <summary>
    /// One group-month exported to its partition files: every symbol-day as the cached client serves it, or the file left out, whole, when
    /// a file of the snapshot is gone, changed or unreadable
    /// </summary>
    [TestClass]
    public class ArchiveGroupExportTests
    {
        private const string Call = "SPXW  261016C06600000";

        private const string Put = "SPXW  261016P06600000";

        private const string MonthFile = "dataset=OPRA.PILLAR/schema=cbbo-1m/month=2026-10/SPXW.OPT.parquet";

        private static readonly DateTime October15 = new(2026, 10, 15);

        private static readonly DateTime October16 = new(2026, 10, 16);

        private static readonly DateTime BuiltUtc = new(2026, 11, 19, 2, 15, 30, DateTimeKind.Utc);

        private static readonly DateTime NowUtc = new(2026, 11, 19, 2, 15, 30, DateTimeKind.Utc);

        private CacheFixture cache;

        private string staging;

        [TestInitialize]
        public void TestInitialize()
        {
            this.cache = new CacheFixture();
            this.staging = Path.Combine(this.cache.Folder, "Staging");
            Directory.CreateDirectory(this.staging);
        }

        [TestCleanup]
        public void TestCleanup()
        {
            this.cache.Dispose();
        }

        [TestMethod]
        public async Task Export_Month_DayFilesFullAndDelta_EveryRecordAsTheClientServesIt()
        {
            this.cache.WriteCbboFile(BuiltUtc, 0, new ArchiveSymbolDay<ICbboRecord>(Call, October15, CacheFixture.CreateCbboRecords(3)), CacheFixture.CbboDay(Call, 2), CacheFixture.CbboDay(Put, 4));
            this.cache.WriteCbboFile(BuiltUtc, 1, CacheFixture.CbboDay(Put, 1));
            this.cache.SaveCbbo(Call, October16, 6600.25, 6600.5);

            ExportRun run = await this.ExportAsync(ExportPartitioning.Month);

            Assert.AreEqual(0, run.LeftOutFiles.Count, string.Join(Environment.NewLine, run.LeftOutFiles.Select(left => left.Reason)));
            ExportedFile written = run.Files.Single();
            Assert.AreEqual(Relative(MonthFile), written.RelativePath);
            Assert.AreEqual(3L, written.SymbolDayCount);
            Assert.AreEqual(6L, written.RowCount);
            Assert.AreEqual(new FileInfo(Path.Combine(this.staging, written.RelativePath)).Length, written.Length);
            Assert.AreEqual(new DateOnly(2026, 10, 15), written.FirstDay);
            Assert.AreEqual(new DateOnly(2026, 10, 16), written.LastDay);
            await this.AssertAsServedAsync(written.RelativePath, (Call, October15), (Call, October16), (Put, October16));
        }

        [TestMethod]
        public async Task Export_DbnPackVersion_EveryRecordAsTheClientServesIt()
        {
            this.cache.SaveCbbo(Call, October15, 6600.5);
            this.cache.SaveCbbo(Call, October16, 6600.25, 6600.5);
            this.cache.SaveCbbo(Put, October16, 12.5);
            ArchiveCompactorOptions options = this.cache.CreateOptions(new FakeTimeProvider(NowUtc));
            options.ArchiveFormat = ArchiveFormat.DbnPack;
            ArchiveCompactionReport report = await new DatabentoArchiveCompactor(options).CompactAsync();
            Assert.AreEqual(1, report.FullFilesWritten);

            ExportRun run = await this.ExportAsync(ExportPartitioning.Month);

            Assert.AreEqual(0, run.LeftOutFiles.Count);
            Assert.AreEqual(4L, run.Files.Single().RowCount);
            await this.AssertAsServedAsync(run.Files.Single().RelativePath, (Call, October15), (Call, October16), (Put, October16));
        }

        [TestMethod]
        public async Task Export_Day_OneFilePerDayInSymbolOrder()
        {
            this.cache.SaveCbbo(Put, October16, 12.5);
            this.cache.SaveCbbo(Call, October16, 6600.5);
            this.cache.SaveCbbo(Call, October15, 6601.5);

            ExportRun run = await this.ExportAsync(ExportPartitioning.Day);

            CollectionAssert.AreEqual(
                new[] { Relative("dataset=OPRA.PILLAR/schema=cbbo-1m/day=2026-10-15/SPXW.OPT.parquet"), Relative("dataset=OPRA.PILLAR/schema=cbbo-1m/day=2026-10-16/SPXW.OPT.parquet") },
                run.Files.Select(file => file.RelativePath).Order(StringComparer.Ordinal).ToArray());
            List<(string Symbol, DateOnly Date, CbboRecordDbn Record)> october16 = await ExportedFiles.ReadAsync(
                Path.Combine(this.staging, Relative("dataset=OPRA.PILLAR/schema=cbbo-1m/day=2026-10-16/SPXW.OPT.parquet")),
                Schema());
            CollectionAssert.AreEqual(new[] { Call, Put }, october16.Select(row => row.Symbol).ToArray());
            Assert.IsTrue(october16.All(row => row.Date == new DateOnly(2026, 10, 16)));
        }

        [TestMethod]
        public async Task Export_RangeCutsTheMonth_OnlyTheRangesDays()
        {
            this.cache.WriteCbboFile(BuiltUtc, 0, new ArchiveSymbolDay<ICbboRecord>(Call, October15, CacheFixture.CreateCbboRecords(3)), CacheFixture.CbboDay(Call, 2));

            ExportRun run = await this.ExportAsync(ExportPartitioning.Month, options => options.FirstDay = new DateOnly(2026, 10, 16));

            ExportedFile written = run.Files.Single();
            Assert.AreEqual(1L, written.SymbolDayCount);
            Assert.AreEqual(new DateOnly(2026, 10, 16), written.FirstDay);
            CollectionAssert.AreEqual(
                new[] { new DateOnly(2026, 10, 16), new DateOnly(2026, 10, 16) },
                (await ExportedFiles.ReadAsync(Path.Combine(this.staging, written.RelativePath), Schema())).Select(row => row.Date).ToArray());
        }

        [TestMethod]
        public async Task Export_EmptySymbolDay_CountedWithNoRows()
        {
            this.cache.SaveCbbo(Call, October16);
            this.cache.SaveCbbo(Put, October16, 12.5);

            ExportRun run = await this.ExportAsync(ExportPartitioning.Month);

            Assert.AreEqual(2L, run.Files.Single().SymbolDayCount);
            Assert.AreEqual(1L, run.Files.Single().RowCount);
        }

        [TestMethod]
        public async Task Export_DayFileReplacedAfterListing_FileLeftOutAndNoCacheFileChanged()
        {
            string dayFile = this.cache.SaveCbbo(Call, October16, 6600.5);
            this.cache.SaveCbbo(Put, October15, 12.5);
            IReadOnlyList<ExportGroupMonth> listing = this.List(ExportPartitioning.Month);
            this.cache.SaveCbbo(Call, October16, 6600.5, 6601.5);
            File.SetLastWriteTimeUtc(dayFile, DateTime.UtcNow.AddMinutes(1));
            Dictionary<string, string> before = this.HashCacheFiles();

            ExportRun run = await this.ExportAsync(ExportPartitioning.Month, listing: listing);

            Assert.AreEqual(0, run.Files.Count);
            Assert.AreEqual(Relative(MonthFile), run.LeftOutFiles.Single().RelativePath);
            StringAssert.Contains(run.LeftOutFiles.Single().Reason, Path.GetFileName(dayFile));
            Assert.IsFalse(File.Exists(Path.Combine(this.staging, Relative(MonthFile))));
            Assert.AreEqual(0, Directory.EnumerateFiles(this.staging, "*", SearchOption.AllDirectories).Count(), "no temporary file is left");
            CollectionAssert.AreEquivalent(before, this.HashCacheFiles());
        }

        [TestMethod]
        public async Task Export_DayFileUnreadable_FileLeftOutWithTheReason_TheOtherDaysWritten()
        {
            string unreadable = this.cache.WriteUnreadableCbbo(Call, October16);
            this.cache.SaveCbbo(Put, October15, 12.5);

            ExportRun run = await this.ExportAsync(ExportPartitioning.Day);

            Assert.AreEqual(Relative("dataset=OPRA.PILLAR/schema=cbbo-1m/day=2026-10-15/SPXW.OPT.parquet"), run.Files.Single().RelativePath);
            ExportLeftOutFile left = run.LeftOutFiles.Single();
            Assert.AreEqual(Relative("dataset=OPRA.PILLAR/schema=cbbo-1m/day=2026-10-16/SPXW.OPT.parquet"), left.RelativePath);
            StringAssert.Contains(left.Reason, Path.GetFileName(unreadable));
            Assert.IsTrue(File.Exists(unreadable), "the export never deletes a cache file");
        }

        [TestMethod]
        [DataRow(ExportPartitioning.Month, "dataset=OPRA.PILLAR/schema=cbbo-1m/month=2026-10/SPXW.OPT.parquet")]
        [DataRow(ExportPartitioning.Day, "dataset=OPRA.PILLAR/schema=cbbo-1m/day=2026-10-*/SPXW.OPT.parquet")]
        public async Task Export_VersionFileGone_TheGroupMonthLeftOut(ExportPartitioning partitioning, string leftOutPath)
        {
            string fullFile = this.cache.WriteCbboFile(BuiltUtc, 0, CacheFixture.CbboDay(Call, 2));
            this.cache.SaveCbbo(Put, October15, 12.5);
            IReadOnlyList<ExportGroupMonth> listing = this.List(partitioning);
            File.Delete(fullFile);

            ExportRun run = await this.ExportAsync(partitioning, listing: listing);

            Assert.AreEqual(0, run.Files.Count);
            Assert.AreEqual(Relative(leftOutPath), run.LeftOutFiles.Single().RelativePath);
            StringAssert.Contains(run.LeftOutFiles.Single().Reason, Path.GetFileName(fullFile));
        }

        [TestMethod]
        public async Task Export_VersionFileRetiredWhileOpen_StillReadAsListedAndTheDeleteSucceeds()
        {
            string fullFile = this.cache.WriteCbboFile(BuiltUtc, 0, CacheFixture.CbboDay(Call, 2));
            CbboRecordDbn[] served = await this.cache.ReadServedCbboAsync(Call, October16);

            ExportRun run = await this.ExportAsync(ExportPartitioning.Month, onVersionOpened: () => File.Delete(fullFile));

            Assert.IsFalse(File.Exists(fullFile));
            Assert.AreEqual(0, run.LeftOutFiles.Count);
            List<(string Symbol, DateOnly Date, CbboRecordDbn Record)> rows = await ExportedFiles.ReadAsync(Path.Combine(this.staging, run.Files.Single().RelativePath), Schema());
            Assert.AreEqual(served.Length, rows.Count);
            for(int i = 0; i < served.Length; ++i)
            {
                Assert.IsNull(Schema().FindDifferentColumn(served[i], rows[i].Record));
            }
        }

        private static CbboArchiveSchema Schema()
        {
            return new CbboArchiveSchema(RType.Cbbo1M);
        }

        private static string Relative(string path)
        {
            return path.Replace('/', Path.DirectorySeparatorChar);
        }

        private IReadOnlyList<ExportGroupMonth> List(ExportPartitioning partitioning, Action<CacheExportOptions> configure = null)
        {
            CacheExportOptions options = new()
            {
                CacheRoot = this.cache.Root,
                ParentDirectory = this.cache.Folder,
                Partitioning = partitioning,
            };
            configure?.Invoke(options);

            return ExportListing.ListGroupMonths(options, CacheMetadata.UtcCutoff);
        }

        private async Task<ExportRun> ExportAsync(
            ExportPartitioning partitioning,
            Action<CacheExportOptions> configure = null,
            IReadOnlyList<ExportGroupMonth> listing = null,
            Action onVersionOpened = null)
        {
            listing ??= this.List(partitioning, configure);
            ExportRun run = new(this.staging, partitioning, new ExportParquetSettings(ArchiveFile.DefaultRowGroupSize, ExportCompression.Zstd, CompressionLevel.Optimal), NullLogger.Instance)
            {
                OnVersionOpened = onVersionOpened,
            };

            foreach(ExportGroupMonth groupMonth in listing)
            {
                await groupMonth.Handler.ExportAsync(groupMonth, run, CancellationToken.None);
            }

            return run;
        }

        private async Task AssertAsServedAsync(string relativePath, params (string Symbol, DateTime Date)[] symbolDays)
        {
            List<(string Symbol, DateOnly Date, CbboRecordDbn Record)> rows = await ExportedFiles.ReadAsync(Path.Combine(this.staging, relativePath), Schema());
            int row = 0;
            foreach((string symbol, DateTime date) in symbolDays)
            {
                foreach(CbboRecordDbn served in await this.ReadAsTheClientServesAsync(symbol, date))
                {
                    Assert.AreEqual(symbol, rows[row].Symbol);
                    Assert.AreEqual(DateOnly.FromDateTime(date), rows[row].Date);
                    string different = Schema().FindDifferentColumn(served, rows[row].Record);
                    Assert.IsNull(different, Invariant($"{symbol} {date:yyyy-MM-dd} row {row}: {different}"));
                    ++row;
                }
            }

            Assert.AreEqual(rows.Count, row, "no other rows");
        }

        /// <summary>
        /// Reads a symbol-day as the cached client serves it: its day file if it has one, else the archive's copy
        /// </summary>
        private async Task<CbboRecordDbn[]> ReadAsTheClientServesAsync(string symbol, DateTime date)
        {
            string dayFile = DayFileName.GetPath(this.cache.CbboDirectory, symbol, date, CacheMetadata.UtcCutoff);
            return File.Exists(dayFile) ? await DayFile.ReadAsync(dayFile, DayFileFormats.Cbbo1Min, CancellationToken.None) : await this.cache.ReadServedCbboAsync(symbol, date);
        }

        private Dictionary<string, string> HashCacheFiles()
        {
            return Directory.EnumerateFiles(this.cache.Root, "*", SearchOption.AllDirectories)
                .ToDictionary(path => path, path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) + File.GetLastWriteTimeUtc(path).Ticks);
        }
    }
}
