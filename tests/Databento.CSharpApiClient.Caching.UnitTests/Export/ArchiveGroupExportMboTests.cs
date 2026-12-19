// Ignore Spelling: Mbo

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Archive.Schemas;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.Caching.Export;
using Databento.CSharpApiClient.Caching.UnitTests.Archive;
using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests.Export
{
    /// <summary>
    /// Order-book days exported to Parquet a slice at a time, from their <c>.dbnday</c> files and from a DbnPack archive alike, every record in the order the cached client serves it;
    /// a day file cut or replaced after the listing leaves its file out whole.
    /// </summary>
    [TestClass]
    public sealed class ArchiveGroupExportMboTests
    {
        private const string Future = "ESZ6";

        private const string Other = "ESH7";

        private static readonly DateTime October15 = new(2026, 10, 15);

        private static readonly DateTime October16 = new(2026, 10, 16);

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
        public async Task Export_MboDayFilesOfManySlices_EveryRecordInTheDaysOrder()
        {
            MboRecordDbn[] busy = MboAcrossTheDay(Future, October16, 2000);
            MboRecordDbn[] quiet = MboAcrossTheDay(Other, October15, 3);
            await this.SaveDayFileAsync(Future, October16, busy);
            await this.SaveDayFileAsync(Other, October15, quiet);

            ExportRun run = await this.ExportAsync();

            Assert.AreEqual(0, run.LeftOutFiles.Count, string.Join(Environment.NewLine, run.LeftOutFiles.Select(left => left.Reason)));
            ExportedFile written = run.Files.Single();
            Assert.AreEqual(2L, written.SymbolDayCount);
            Assert.AreEqual(2003L, written.RowCount);
            await this.AssertRowsAsync(written.RelativePath, (Other, October15, quiet), (Future, October16, busy));
        }

        [TestMethod]
        public async Task Export_MboDbnPackVersion_EveryRecordInTheDaysOrder()
        {
            MboRecordDbn[] busy = MboAcrossTheDay(Future, October16, 1200);
            MboRecordDbn[] quiet = MboAcrossTheDay(Future, October15, 5);
            await this.SaveDayFileAsync(Future, October16, busy);
            await this.SaveDayFileAsync(Future, October15, quiet);
            ArchiveCompactorOptions options = this.cache.CreateOptions(new FakeTimeProvider(NowUtc));
            options.ArchiveFormat = ArchiveFormat.DbnPack;
            Assert.AreEqual(1, (await new DatabentoArchiveCompactor(options).CompactAsync()).FullFilesWritten);
            Assert.IsFalse(File.Exists(this.DayFilePath(Future, October16)), "the day is served from the archive");

            ExportRun run = await this.ExportAsync();

            Assert.AreEqual(0, run.LeftOutFiles.Count, string.Join(Environment.NewLine, run.LeftOutFiles.Select(left => left.Reason)));
            Assert.AreEqual(1205L, run.Files.Single().RowCount);
            await this.AssertRowsAsync(run.Files.Single().RelativePath, (Future, October15, quiet), (Future, October16, busy));
        }

        [TestMethod]
        public async Task Export_MboDayFileCut_FileLeftOutWithTheReason_AndNoTemporaryFileLeft()
        {
            await this.SaveDayFileAsync(Future, October16, MboAcrossTheDay(Future, October16, 2000));
            string path = this.DayFilePath(Future, October16);
            byte[] bytes = File.ReadAllBytes(path);
            File.WriteAllBytes(path, bytes.AsSpan(0, bytes.Length / 2).ToArray());

            ExportRun run = await this.ExportAsync();

            Assert.AreEqual(0, run.Files.Count);
            StringAssert.Contains(run.LeftOutFiles.Single().Reason, Path.GetFileName(path));
            Assert.AreEqual(0, Directory.EnumerateFiles(this.staging, "*", SearchOption.AllDirectories).Count(), "no temporary file is left");
            Assert.IsTrue(File.Exists(path), "the export never deletes a cache file");
        }

        [TestMethod]
        public async Task Export_MboDayFileCorruptMidway_FileLeftOut_AndNoTemporaryFileLeft()
        {
            await this.SaveDayFileAsync(Future, October16, MboAcrossTheDay(Future, October16, 2000));
            string path = this.DayFilePath(Future, October16);
            byte[] bytes = File.ReadAllBytes(path);
            for(int i = bytes.Length / 2; i < (bytes.Length / 2) + 64; ++i)
            {
                bytes[i] ^= 0xFF;
            }

            File.WriteAllBytes(path, bytes);

            ExportRun run = await this.ExportAsync();

            Assert.AreEqual(0, run.Files.Count);
            StringAssert.Contains(run.LeftOutFiles.Single().Reason, Path.GetFileName(path));
            Assert.AreEqual(0, Directory.EnumerateFiles(this.staging, "*", SearchOption.AllDirectories).Count(), "no temporary file is left");
        }

        [TestMethod]
        public async Task Export_MboEmptyDayFile_CountedWithNoRows()
        {
            await this.SaveDayFileAsync(Future, October16, Array.Empty<MboRecordDbn>());
            await this.SaveDayFileAsync(Other, October16, MboAcrossTheDay(Other, October16, 3));

            ExportRun run = await this.ExportAsync();

            Assert.AreEqual(0, run.LeftOutFiles.Count, string.Join(Environment.NewLine, run.LeftOutFiles.Select(left => left.Reason)));
            Assert.AreEqual(2L, run.Files.Single().SymbolDayCount);
            Assert.AreEqual(3L, run.Files.Single().RowCount);
        }

        [TestMethod]
        public async Task Export_MboDayFileReplacedAfterListing_FileLeftOut_AndNoTemporaryFileLeft()
        {
            await this.SaveDayFileAsync(Future, October16, MboAcrossTheDay(Future, October16, 2000));
            IReadOnlyList<ExportGroupMonth> listing = this.List();
            string path = this.DayFilePath(Future, October16);
            Assert.IsTrue(await DayFile.WriteAsync(path, DayFileFormats.Mbo, Datasets.GlbxMdp3, Future, October16, MboAcrossTheDay(Future, October16, 1999), overwrite: true, CancellationToken.None));
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));

            ExportRun run = await this.ExportAsync(listing);

            Assert.AreEqual(0, run.Files.Count);
            StringAssert.Contains(run.LeftOutFiles.Single().Reason, Path.GetFileName(path));
            Assert.AreEqual(0, Directory.EnumerateFiles(this.staging, "*", SearchOption.AllDirectories).Count(), "no temporary file is left");
        }

        /// <summary>
        /// Creates MBO records of a symbol spread evenly over a day, so a day of many records spans every slice, each with its own values and order id
        /// </summary>
        private static MboRecordDbn[] MboAcrossTheDay(string symbol, DateTime day, int count)
        {
            MboRecordDbn[] records = Enumerable.Range(1, count).Select(ArchiveTestRecords.CreateFullyPopulated<MboRecordDbn>).ToArray();
            for(int i = 0; i < records.Length; ++i)
            {
                records[i].Symbol = symbol;
                records[i].OrderId = (ulong)(i + 1);
                records[i].TsReceivedUtc = DateTime.SpecifyKind(day, DateTimeKind.Utc).AddHours(i * 24.0 / count);
            }

            return records;
        }

        private static MboArchiveSchema Schema()
        {
            return new MboArchiveSchema(RType.Mbo);
        }

        private string DayFilePath(string symbol, DateTime day)
        {
            return DayFileName.GetPath(this.cache.MonthDirectory(Datasets.GlbxMdp3, DataModel.Schema.Mbo, day.Year, day.Month), symbol, day, CacheMetadata.UtcCutoff, DbnDayFile.Extension);
        }

        private async Task SaveDayFileAsync(string symbol, DateTime day, MboRecordDbn[] records)
        {
            CacheMetadata.EnsureCreated(this.cache.Root);
            Assert.IsTrue(await DayFile.WriteAsync(this.DayFilePath(symbol, day), DayFileFormats.Mbo, Datasets.GlbxMdp3, symbol, day, records, overwrite: false, CancellationToken.None));
        }

        private IReadOnlyList<ExportGroupMonth> List()
        {
            CacheExportOptions options = new()
            {
                CacheRoot = this.cache.Root,
                ParentDirectory = this.cache.Folder,
                Partitioning = ExportPartitioning.Month,
            };

            return ExportListing.ListGroupMonths(options, CacheMetadata.UtcCutoff);
        }

        private async Task<ExportRun> ExportAsync(IReadOnlyList<ExportGroupMonth> listing = null)
        {
            listing ??= this.List();
            ExportParquetSettings settings = new(ArchiveFile.DefaultRowGroupSize, ExportCompression.Zstd, CompressionLevel.Optimal);
            ExportRun run = new(this.staging, ExportPartitioning.Month, settings, NullLogger.Instance);
            foreach(ExportGroupMonth groupMonth in listing)
            {
                await groupMonth.Handler.ExportAsync(groupMonth, run, CancellationToken.None);
            }

            return run;
        }

        private async Task AssertRowsAsync(string relativePath, params (string Symbol, DateTime Date, MboRecordDbn[] Records)[] symbolDays)
        {
            List<(string Symbol, DateOnly Date, MboRecordDbn Record)> rows = await ExportedFiles.ReadAsync(Path.Combine(this.staging, relativePath), Schema());
            int row = 0;
            foreach((string symbol, DateTime date, MboRecordDbn[] records) in symbolDays)
            {
                foreach(MboRecordDbn expected in records)
                {
                    Assert.AreEqual(symbol, rows[row].Symbol);
                    Assert.AreEqual(DateOnly.FromDateTime(date), rows[row].Date);
                    string different = Schema().FindDifferentColumn(expected, rows[row].Record);
                    Assert.IsNull(different, Invariant($"{symbol} {date:yyyy-MM-dd} row {row}: {different}"));
                    ++row;
                }
            }

            Assert.AreEqual(rows.Count, row, "no other rows");
        }
    }
}
