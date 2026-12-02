// Ignore Spelling: Cbbo

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Archive.Schemas;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests.Archive
{
    /// <summary>
    /// The catalog keeps each archive file it reads open for the next read, and closes it once no version it holds lists the file: a
    /// new full file or delta generation, the least recently used versions beyond the memory budget, a file found unreadable, or the catalog disposed.
    /// </summary>
    [TestClass]
    public sealed class ArchiveCatalogTests
    {
        private const string Call = "SPXW  261016C06600000";

        private const string Put = "SPXW  261016P06600000";

        private static readonly DateTime October16 = new(2026, 10, 16);

        private static readonly DateTime FullBuiltUtc = new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);

        private static readonly CbboArchiveSchema Schema = new(RType.Cbbo1M);

        private CacheFixture cache;

        private ArchiveCatalog catalog;

        [TestInitialize]
        public void Initialize()
        {
            this.cache = new CacheFixture();
            this.catalog = CreateCatalog(CachedDatabentoClientOptions.DefaultArchiveMemoryBudget);
        }

        [TestCleanup]
        public void Cleanup()
        {
            this.catalog.Dispose();
            this.cache.Dispose();
        }

        [TestMethod]
        public async Task ReadSymbolDayAsync_FileRead_IsKeptOpenForTheNextRead()
        {
            string full = this.cache.WriteCbboFile(FullBuiltUtc, 0, Day(Call, 2), Day(Put, 3));

            Assert.AreEqual(2, (await this.ReadAsync(Call)).Length);
            Assert.AreEqual(3, (await this.ReadAsync(Put)).Length);

            Assert.AreEqual(1, this.catalog.OpenFileCount);
            AssertHeldOpen(full, true);
        }

        [TestMethod]
        public async Task ReadSymbolDayAsync_NewDeltaGeneration_ClosesTheDeltaItReplacesAndKeepsTheFullFile()
        {
            string full = this.cache.WriteCbboFile(FullBuiltUtc, 0, Day(Call, 2));
            string firstDelta = this.cache.WriteCbboFile(FullBuiltUtc, 1, Day(Put, 3));
            Assert.AreEqual(3, (await this.ReadAsync(Put)).Length);
            Assert.AreEqual(2, this.catalog.OpenFileCount);

            this.cache.WriteCbboFile(FullBuiltUtc, 2, Day(Put, 4));

            Assert.AreEqual(4, (await this.ReadAsync(Put)).Length);
            Assert.AreEqual(2, (await this.ReadAsync(Call)).Length);
            Assert.AreEqual(2, this.catalog.OpenFileCount, "the full file and the new delta");
            AssertHeldOpen(firstDelta, false);
            AssertHeldOpen(full, true);
        }

        [TestMethod]
        public async Task ReadSymbolDayAsync_NewFullFile_ClosesTheOldOne()
        {
            string old = this.cache.WriteCbboFile(FullBuiltUtc, 0, Day(Call, 2));
            Assert.AreEqual(2, (await this.ReadAsync(Call)).Length);

            this.cache.WriteCbboFile(FullBuiltUtc.AddDays(1), 0, Day(Call, 5));

            Assert.AreEqual(5, (await this.ReadAsync(Call)).Length);
            Assert.AreEqual(1, this.catalog.OpenFileCount);
            AssertHeldOpen(old, false);
        }

        [TestMethod]
        public async Task ReadSymbolDayAsync_GroupMonthsBeyondTheMemoryBudget_ClosesTheLeastRecentlyUsed()
        {
            string[] files = Enumerable.Range(0, 3).Select(this.WriteMonthFile).ToArray();
            long fileMemory = await EstimateMemoryAsync(files[0]);
            this.UseCatalog((fileMemory * 5) / 2);

            await this.ReadMonthAsync(0);
            await this.ReadMonthAsync(1);
            await this.ReadMonthAsync(0);

            // a third file passes the budget of two and a half: the month read longest ago goes, not the month opened first
            await this.ReadMonthAsync(2);

            Assert.AreEqual(2, this.catalog.OpenFileCount);
            AssertHeldOpen(files[0], true);
            AssertHeldOpen(files[1], false);
            AssertHeldOpen(files[2], true);

            // what a handle shows on Windows only, the count of files opened shows anywhere: reads of the months kept open no file
            int opened = this.catalog.TotalFilesOpened;
            await this.ReadMonthAsync(0);
            await this.ReadMonthAsync(2);
            Assert.AreEqual(opened, this.catalog.TotalFilesOpened, "months 0 and 2 were kept open");
            await this.ReadMonthAsync(1);
            Assert.AreEqual(opened + 1, this.catalog.TotalFilesOpened, "month 1 was closed");
        }

        [TestMethod]
        public async Task ReadSymbolDayAsync_GroupMonthLargerThanTheMemoryBudget_IsKeptOpenUntilAnotherIsRead()
        {
            string[] files = Enumerable.Range(0, 2).Select(this.WriteMonthFile).ToArray();
            this.UseCatalog(1);

            await this.ReadMonthAsync(0);
            await this.ReadMonthAsync(0);
            Assert.AreEqual(1, this.catalog.OpenFileCount, "the version read last is kept, whatever its size");
            Assert.AreEqual(1, this.catalog.TotalFilesOpened, "the second read found the file open");
            AssertHeldOpen(files[0], true);

            await this.ReadMonthAsync(1);
            Assert.AreEqual(1, this.catalog.OpenFileCount);
            AssertHeldOpen(files[0], false);
            AssertHeldOpen(files[1], true);
            await this.ReadMonthAsync(1);
            Assert.AreEqual(2, this.catalog.TotalFilesOpened, "month 1 was kept open and month 0 closed");
        }

        [TestMethod]
        public async Task ReadSymbolDayAsync_MoreGroupMonthsThanHeldWithinTheBudget_ClosesTheLeastRecentlyUsed()
        {
            // months of one symbol each take little heap, so the count caps them, as it caps the file handles they hold
            string[] files = Enumerable.Range(0, ArchiveCatalog.MaxHeldVersions + 1).Select(this.WriteMonthFile).ToArray();
            for(int month = 0; month < files.Length; ++month)
            {
                await this.ReadMonthAsync(month);
            }

            Assert.AreEqual(ArchiveCatalog.MaxHeldVersions, this.catalog.OpenFileCount);
            int opened = this.catalog.TotalFilesOpened;
            await this.ReadMonthAsync(files.Length - 1);
            Assert.AreEqual(opened, this.catalog.TotalFilesOpened, "the month read last was kept open");
            await this.ReadMonthAsync(0);
            Assert.AreEqual(opened + 1, this.catalog.TotalFilesOpened, "the month read first was closed");
        }

        [TestMethod]
        public async Task ReadSymbolDayAsync_FileReplacedByOneThatCannotBeRead_ClosesIt()
        {
            string full = this.cache.WriteCbboFile(FullBuiltUtc, 0, Day(Call, 2));
            Assert.AreEqual(2, (await this.ReadAsync(Call)).Length);

            File.WriteAllBytes(full, new byte[] { 1, 2, 3 });

            Assert.IsNull(await this.ReadAsync(Call));
            Assert.AreEqual(0, this.catalog.OpenFileCount);
        }

        [TestMethod]
        public async Task ReadSymbolDayAsync_DeltaReplacedByOneThatCannotBeRead_OpensTheFullFileAgain()
        {
            this.cache.WriteCbboFile(FullBuiltUtc, 0, Day(Call, 2));
            string delta = this.cache.WriteCbboFile(FullBuiltUtc, 1, Day(Put, 3));
            Assert.AreEqual(3, (await this.ReadAsync(Put)).Length);

            // the delta found unreadable drops the version the full file was taken from, closing it
            File.WriteAllBytes(delta, new byte[] { 1, 2, 3 });

            // the first read is served through a handle of its own; the next finds the full file closed and opens it again
            Assert.AreEqual(2, (await this.ReadAsync(Call)).Length);
            Assert.AreEqual(2, (await this.ReadAsync(Call)).Length);
            Assert.AreEqual(1, this.catalog.OpenFileCount);
        }

        [TestMethod]
        public async Task ContainsSymbolDayAsync_FileListed_KeepsItOpenForTheRead()
        {
            this.cache.WriteCbboFile(FullBuiltUtc, 0, Day(Call, 2));

            Assert.IsTrue(await this.catalog.ContainsSymbolDayAsync(DayFileFormats.Cbbo1Min, this.GetFolder(October16), Call, October16, strict: true));
            Assert.AreEqual(2, (await this.ReadAsync(Call)).Length);

            Assert.AreEqual(1, this.catalog.OpenFileCount);
        }

        [TestMethod]
        public async Task Dispose_FilesOpen_ClosesThemAndRefusesReads()
        {
            string full = this.cache.WriteCbboFile(FullBuiltUtc, 0, Day(Call, 2));
            Assert.AreEqual(2, (await this.ReadAsync(Call)).Length);

            this.catalog.Dispose();

            Assert.AreEqual(0, this.catalog.OpenFileCount);
            AssertHeldOpen(full, false);
            await Assert.ThrowsExceptionAsync<ObjectDisposedException>(() => this.ReadAsync(Call));
        }

        [TestMethod]
        public async Task ReadSymbolDayAsync_VersionsReplacedDuringReads_ServesEveryRead()
        {
            const int Generations = 50;
            this.cache.WriteCbboFile(FullBuiltUtc, 0, Day(Call, 2));
            int published = 0;
            Task<int>[] readers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                int reads = 0;
                while(Volatile.Read(ref published) < Generations)
                {
                    Assert.IsNotNull(await this.ReadAsync(Call));
                    ++reads;
                }

                return reads;
            })).ToArray();

            // each delta generation replaces the version the reads hold, closing the delta before it; published whole, as a compaction does
            for(int generation = 1; generation <= Generations; ++generation)
            {
                string written = ArchiveTestRecords.WriteFile(Schema, this.cache.Folder, new ArchiveFileIdentity(CacheFixture.Opra, CacheFixture.Cbbo, "SPXW.OPT", 2026, 10, "UTC", FullBuiltUtc, generation), Day(Call, 3));
                File.Move(written, Path.Combine(this.cache.CbboDirectory, Path.GetFileName(written)));
                Interlocked.Increment(ref published);
                await Task.Delay(1);
            }

            Assert.IsTrue((await Task.WhenAll(readers)).All(reads => reads > 0), "every reader read while versions were replaced");
        }

        [TestMethod]
        public async Task ReadSymbolDayAsync_FileAnotherProcessHoldsUntilTheFirstWait_ServesTheDayAndReportsNothing()
        {
            string full = this.cache.WriteCbboFile(FullBuiltUtc, 0, Day(Call, 2));
            FakeTimeProvider clock = new(new DateTime(2026, 11, 2, 12, 0, 0, DateTimeKind.Utc));
            List<string> reported = this.UseReportingCatalog(clock);
            FileStream held = new(full, FileMode.Open, FileAccess.Read, FileShare.None);
            clock.OnWait = _ => held.Dispose();

            CbboRecordDbn[] read = await this.ReadAsync(Call);

            held.Dispose();
            Assert.AreEqual(2, read.Length);
            CollectionAssert.AreEqual(new[] { HeldFileRetry.RetryWaits[0] }, clock.Waits.ToArray(), "opened again once the hold ended");
            Assert.AreEqual(0, reported.Count);
        }

        [TestMethod]
        public async Task ReadSymbolDayAsync_FileAnotherProcessHoldsThroughEveryTry_ThrowsAndServesTheDayOnceReleased()
        {
            string full = this.cache.WriteCbboFile(FullBuiltUtc, 0, Day(Call, 2));
            FakeTimeProvider clock = new(new DateTime(2026, 11, 2, 12, 0, 0, DateTimeKind.Utc));
            List<string> reported = this.UseReportingCatalog(clock);

            using(new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                IOException refused = await Assert.ThrowsExceptionAsync<IOException>(() => this.ReadAsync(Call), "never read as not cached, which would download the day again");
                Assert.IsTrue(HeldFileRetry.IsSharingViolation(refused));
            }

            CollectionAssert.AreEqual(HeldFileRetry.RetryWaits.ToArray(), clock.Waits.ToArray());
            Assert.AreEqual(0, reported.Count, "a held file is whole, so it is never reported unreadable");
            Assert.AreEqual(2, (await this.ReadAsync(Call)).Length, "and read as soon as it is released, not 10 minutes later");
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task ContainsSymbolDayAsync_FileAnotherProcessHolds_ThrowsStrictOrNot(bool strict)
        {
            string full = this.cache.WriteCbboFile(FullBuiltUtc, 0, Day(Call, 2));
            FakeTimeProvider clock = new(new DateTime(2026, 11, 2, 12, 0, 0, DateTimeKind.Utc));
            List<string> reported = this.UseReportingCatalog(clock);

            using(new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                // whether the file lists the day is unknown, not no: no would have a caller download the day again
                await Assert.ThrowsExceptionAsync<IOException>(() => this.catalog.ContainsSymbolDayAsync(DayFileFormats.Cbbo1Min, this.GetFolder(October16), Call, October16, strict));
            }

            Assert.AreEqual(0, reported.Count);
            Assert.IsTrue(await this.catalog.ContainsSymbolDayAsync(DayFileFormats.Cbbo1Min, this.GetFolder(October16), Call, October16, strict));
        }

        /// <summary>
        /// Replaces the catalog by one that goes by the clock given and notes each file it reports unreadable
        /// </summary>
        /// <returns>The paths reported</returns>
        private List<string> UseReportingCatalog(FakeTimeProvider clock)
        {
            List<string> reported = new();
            this.catalog.Dispose();
            this.catalog = new ArchiveCatalog(clock, (path, _) =>
            {
                lock(reported)
                {
                    reported.Add(path);
                }
            }, NullLogger.Instance, CachedDatabentoClientOptions.DefaultArchiveMemoryBudget);
            return reported;
        }

        private static ArchiveCatalog CreateCatalog(long memoryBudgetBytes)
        {
            return new ArchiveCatalog(new FakeTimeProvider(new DateTime(2026, 11, 2, 12, 0, 0, DateTimeKind.Utc)), (path, ex) => { }, NullLogger.Instance, memoryBudgetBytes);
        }

        private static ArchiveSymbolDay<ICbboRecord> Day(string symbol, int records)
        {
            return new ArchiveSymbolDay<ICbboRecord>(symbol, October16, CacheFixture.CreateCbboRecords(records));
        }

        /// <summary>
        /// Asserts whether a handle holds the file open, which only Windows tells: it refuses an open that shares nothing
        /// </summary>
        private static void AssertHeldOpen(string path, bool expected)
        {
            if(!OperatingSystem.IsWindows())
            {
                return;
            }

            bool held = false;
            try
            {
                using(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                }
            }
            catch(IOException)
            {
                held = true;
            }

            Assert.AreEqual(expected, held, path);
        }

        private static DateTime MonthDate(int month)
        {
            return new DateTime(2020 + (month / 12), (month % 12) + 1, 16, 0, 0, 0, DateTimeKind.Utc);
        }

        private static async Task<long> EstimateMemoryAsync(string path)
        {
            await using(ArchiveFileReader<ICbboRecord, CbboRecordDbn> reader = await ArchiveFile.OpenAsync(path, Schema))
            {
                return reader.EstimatedMemoryBytes;
            }
        }

        /// <summary>
        /// Writes the full file of one group-month, from January 2020 on, with one symbol-day of one record
        /// </summary>
        private string WriteMonthFile(int month)
        {
            DateTime date = MonthDate(month);
            ArchiveFileIdentity identity = new(CacheFixture.Opra, CacheFixture.Cbbo, "SPXW.OPT", date.Year, date.Month, "UTC", date.AddMonths(1));
            return ArchiveTestRecords.WriteFile(Schema, this.cache.MonthDirectory(CacheFixture.Opra, CacheFixture.Cbbo, date.Year, date.Month), identity, new ArchiveSymbolDay<ICbboRecord>(Call, date, CacheFixture.CreateCbboRecords(1)));
        }

        private async Task ReadMonthAsync(int month)
        {
            Assert.AreEqual(1, (await this.ReadAsync(Call, MonthDate(month))).Length);
        }

        private void UseCatalog(long memoryBudgetBytes)
        {
            this.catalog.Dispose();
            this.catalog = CreateCatalog(memoryBudgetBytes);
        }

        private CacheMonthFolder GetFolder(DateTime date)
        {
            return new CacheMonthFolder(this.cache.Root, CacheFixture.Opra, CacheFixture.Cbbo, date.Year, date.Month, CacheMetadata.UtcCutoff);
        }

        private Task<CbboRecordDbn[]> ReadAsync(string symbol, DateTime? date = null)
        {
            DateTime day = date ?? October16;
            return this.catalog.ReadSymbolDayAsync(DayFileFormats.Cbbo1Min, this.GetFolder(day), symbol, day, logServed: false);
        }
    }
}
