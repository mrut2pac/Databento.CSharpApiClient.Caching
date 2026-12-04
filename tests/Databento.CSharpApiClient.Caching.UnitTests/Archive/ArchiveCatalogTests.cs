// Ignore Spelling: Cbbo

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Archive.DbnPack;
using Databento.CSharpApiClient.Caching.Archive.Schemas;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests.Archive
{
    /// <summary>
    /// The catalog keeps the indexes of the versions it reads, the least recently used dropped beyond the memory budget, and keeps each file open apart,
    /// closed when a new full file or delta generation replaces it, when more files are open than the cap, when no read used it for an idle interval,
    /// when it is found unreadable, or when the catalog is disposed.
    /// Dropping an index closes no file.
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

        private FakeTimeProvider clock;

        private ArchiveCatalog catalog;

        /// <summary>
        /// Files the catalog reported unreadable
        /// </summary>
        private int unreadableReports;

        [TestInitialize]
        public void Initialize()
        {
            this.cache = new CacheFixture();
            this.clock = new FakeTimeProvider(new DateTime(2026, 11, 2, 12, 0, 0, DateTimeKind.Utc));
            this.catalog = this.CreateCatalog(CachedDatabentoClientOptions.DefaultArchiveIndexMemoryBudget);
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
        public async Task ReadSymbolDayAsync_GroupMonthsBeyondTheMemoryBudget_DropsTheLeastRecentlyUsedIndexAndKeepsItsFileOpen()
        {
            string[] files = Enumerable.Range(0, 3).Select(this.WriteMonthFile).ToArray();
            await this.ReadMonthAsync(0);
            long indexMemory = this.catalog.HeldIndexMemoryBytes;
            this.UseCatalog((indexMemory * 5) / 2);

            await this.ReadMonthAsync(0);
            await this.ReadMonthAsync(1);
            await this.ReadMonthAsync(0);

            // a third index passes the budget of two and a half: the month read longest ago goes, not the month read first
            await this.ReadMonthAsync(2);

            Assert.AreEqual(2 * indexMemory, this.catalog.HeldIndexMemoryBytes);
            Assert.AreEqual(3, this.catalog.OpenFileCount, "dropping an index closes no file");
            AssertHeldOpen(files[1], true);
            int indexesRead = this.catalog.TotalIndexesRead;
            await this.ReadMonthAsync(0);
            await this.ReadMonthAsync(2);
            Assert.AreEqual(indexesRead, this.catalog.TotalIndexesRead, "the indexes of months 0 and 2 were kept");
            await this.ReadMonthAsync(1);
            Assert.AreEqual(indexesRead + 1, this.catalog.TotalIndexesRead, "month 1's index was dropped");
        }

        [TestMethod]
        public async Task ReadSymbolDayAsync_GroupMonthLargerThanTheMemoryBudget_KeepsItsIndexUntilAnotherIsRead()
        {
            string[] files = Enumerable.Range(0, 2).Select(this.WriteMonthFile).ToArray();
            this.UseCatalog(1);

            await this.ReadMonthAsync(0);
            await this.ReadMonthAsync(0);
            Assert.AreEqual(1, this.catalog.TotalIndexesRead, "the version read last is kept, whatever its size");
            Assert.AreEqual(1, this.catalog.TotalFilesOpened, "the second read found the file open");

            await this.ReadMonthAsync(1);
            await this.ReadMonthAsync(1);
            Assert.AreEqual(2, this.catalog.TotalIndexesRead, "month 1's index was kept");
            Assert.AreEqual(2, this.catalog.OpenFileCount, "month 0's file stays open without its index");
            AssertHeldOpen(files[0], true);
            await this.ReadMonthAsync(0);
            Assert.AreEqual(3, this.catalog.TotalIndexesRead, "month 0's index was dropped");
        }

        [TestMethod]
        public async Task ReadSymbolDayAsync_MoreFilesThanTheOpenFileCap_ClosesTheLeastRecentlyUsedAndKeepsItsIndex()
        {
            string[] files = Enumerable.Range(0, 3).Select(this.WriteMonthFile).ToArray();
            this.UseCatalog(CachedDatabentoClientOptions.DefaultArchiveIndexMemoryBudget, maxOpenFiles: 2);

            for(int month = 0; month < files.Length; ++month)
            {
                await this.ReadMonthAsync(month);
            }

            Assert.AreEqual(2, this.catalog.OpenFileCount);
            AssertHeldOpen(files[0], false);
            AssertHeldOpen(files[2], true);
            int opened = this.catalog.TotalFilesOpened;
            await this.ReadMonthAsync(0);
            Assert.AreEqual(opened + 1, this.catalog.TotalFilesOpened, "the month read first was closed");
            Assert.AreEqual(files.Length, this.catalog.TotalIndexesRead, "and opened again without reading its index");
        }

        [TestMethod]
        public async Task ReadSymbolDayAsync_OpenParquetFilesBeyondTheirBudget_ClosesTheLeastRecentlyUsedAndKeepsItsIndex()
        {
            string[] files = Enumerable.Range(0, 3).Select(this.WriteMonthFile).ToArray();
            long readerMemory;
            await using(ArchiveFileReader<ICbboRecord, CbboRecordDbn> reader = await ArchiveFile.OpenAsync(files[0], Schema))
            {
                readerMemory = reader.EstimatedMemoryBytes;
            }

            this.catalog.Dispose();
            this.catalog = new ArchiveCatalog(
                this.clock,
                (path, ex) => Interlocked.Increment(ref this.unreadableReports),
                NullLogger.Instance,
                CachedDatabentoClientOptions.DefaultArchiveIndexMemoryBudget,
                openParquetFileMemoryBudgetBytes: (readerMemory * 5) / 2);

            await this.ReadMonthAsync(0);
            await this.ReadMonthAsync(1);
            await this.ReadMonthAsync(0);
            await this.ReadMonthAsync(2);

            Assert.AreEqual(2, this.catalog.OpenFileCount);
            AssertHeldOpen(files[1], false);
            AssertHeldOpen(files[0], true);
            await this.ReadMonthAsync(1);
            Assert.AreEqual(3, this.catalog.TotalIndexesRead, "opened again without reading its index");
        }

        [TestMethod]
        public async Task ReadSymbolDayAsync_FileIdleForAnInterval_IsClosedAndOpenedAgainWithoutReadingItsIndex()
        {
            string full = this.cache.WriteCbboFile(FullBuiltUtc, 0, Day(Call, 2));
            Assert.AreEqual(2, (await this.ReadAsync(Call)).Length);

            this.clock.FirePeriodicTimers();
            Assert.AreEqual(1, this.catalog.OpenFileCount, "read since the catalog started");
            this.clock.FirePeriodicTimers();

            Assert.AreEqual(0, this.catalog.OpenFileCount);
            AssertHeldOpen(full, false);
            Assert.AreEqual(2, (await this.ReadAsync(Call)).Length);
            Assert.AreEqual(1, this.catalog.TotalIndexesRead);
            Assert.AreEqual(2, this.catalog.TotalFilesOpened);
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
        public async Task ReadSymbolDayAsync_DeltaReplacedByOneThatCannotBeRead_KeepsTheFullFileOpen()
        {
            string full = this.cache.WriteCbboFile(FullBuiltUtc, 0, Day(Call, 2));
            string delta = this.cache.WriteCbboFile(FullBuiltUtc, 1, Day(Put, 3));
            Assert.AreEqual(3, (await this.ReadAsync(Put)).Length);

            File.WriteAllBytes(delta, new byte[] { 1, 2, 3 });

            Assert.AreEqual(2, (await this.ReadAsync(Call)).Length);
            Assert.AreEqual(2, (await this.ReadAsync(Call)).Length);
            Assert.AreEqual(1, this.catalog.OpenFileCount, "the delta is closed, the full file kept");
            AssertHeldOpen(full, true);
            Assert.AreEqual(1, this.unreadableReports);
        }

        [TestMethod]
        [SupportedOSPlatform("windows")]
        public async Task ReadSymbolDayAsync_ReadFailingOnTheDisk_ThrowsAndLeavesTheFileReadable()
        {
            if(!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("Only Windows refuses a read of a range another handle locks.");
            }

            string path = await this.WriteDbnPackFileAsync(Day(Call, 50), Day(Put, 2));
            Assert.AreEqual(50, (await this.ReadAsync(Call)).Length);
            DbnPackEntry entry;
            using(DbnPackReader reader = await DbnPackReader.OpenAsync(path, CancellationToken.None))
            {
                Assert.IsTrue(reader.Index.TryLocate(Call, October16.Day, out entry));
            }

            int opened = this.catalog.TotalFilesOpened;
            using(FileStream locker = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                locker.Lock(entry.BlockOffset, entry.DayBlocksLength);
                await Assert.ThrowsExceptionAsync<IOException>(() => this.ReadAsync(Call), "the read fails, rather than reading as not cached");
                locker.Unlock(entry.BlockOffset, entry.DayBlocksLength);
            }

            Assert.AreEqual(opened + 1, this.catalog.TotalFilesOpened, "the file was opened again for the second try");
            Assert.AreEqual(0, this.unreadableReports);
            Assert.AreEqual(50, (await this.ReadAsync(Call)).Length, "served once the disk reads again, not left out as unreadable");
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
                string written = ArchiveTestRecords.WriteFile(
                    Schema,
                    this.cache.Folder,
                    new ArchiveFileIdentity(CacheFixture.Opra, CacheFixture.Cbbo, "SPXW.OPT", 2026, 10, "UTC", FullBuiltUtc, generation),
                    Day(Call, 3));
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

        [TestMethod]
        public async Task ReadSymbolDayAsync_DbnPackReadsWhileEveryReadEvictsAnother_ServesEveryReadAndReportsNothing()
        {
            // a budget of one byte and one open file: each read of another month drops the index and closes the file the last one used
            const int Months = 4;
            for(int month = 0; month < Months; ++month)
            {
                await this.WriteDbnPackMonthFileAsync(month);
            }

            this.UseCatalog(1, maxOpenFiles: 1);
            int failures = 0;
            Task[] readers = Enumerable.Range(0, 8).Select(reader => Task.Run(async () =>
            {
                for(int i = 0; i < 100; ++i)
                {
                    DateTime date = MonthDate((reader + i) % Months);
                    CbboRecordDbn[] records = await this.ReadAsync(Call, date);
                    if(records?.Length != 20)
                    {
                        Interlocked.Increment(ref failures);
                    }
                }
            })).ToArray();

            await Task.WhenAll(readers);

            Assert.AreEqual(0, failures, "every read served its day");
            Assert.AreEqual(0, this.unreadableReports, "no good file reported unreadable");
        }

        [TestMethod]
        public void IsBadContent_ReadFailures_MarkOnlyWhatTheFileHolds()
        {
            Assert.IsTrue(ArchiveCatalog.IsBadContent(new InvalidDataException("a block that does not decode")));
            Assert.IsTrue(ArchiveCatalog.IsBadContent(new EndOfStreamException("a file cut short")));
            Assert.IsFalse(ArchiveCatalog.IsBadContent(new IOException("The handle is invalid.")), "the handle's failure, not the file's");
            Assert.IsFalse(ArchiveCatalog.IsBadContent(new IOException("Data error (cyclic redundancy check).", unchecked((int)0x80070017))), "the disk's failure");
            Assert.IsFalse(ArchiveCatalog.IsBadContent(new FileNotFoundException()), "a retired file, listed again");
        }

        [TestMethod]
        public void IsDiskFailure_ReadFailures_RetryOnlyTheDisksAndTheHandles()
        {
            Assert.IsTrue(ArchiveCatalog.IsDiskFailure(new IOException("The handle is invalid.")));
            Assert.IsTrue(ArchiveCatalog.IsDiskFailure(new IOException("Data error (cyclic redundancy check).", unchecked((int)0x80070017))));
            Assert.IsFalse(ArchiveCatalog.IsDiskFailure(new EndOfStreamException()), "a file cut short reads the same again");
            Assert.IsFalse(ArchiveCatalog.IsDiskFailure(new InvalidDataException()));
            Assert.IsFalse(ArchiveCatalog.IsDiskFailure(new FileNotFoundException()), "a retired file, listed again");
        }

        /// <summary>
        /// Replaces the catalog by one that goes by the clock given and notes each file it reports unreadable
        /// </summary>
        /// <returns>The paths reported</returns>
        private List<string> UseReportingCatalog(FakeTimeProvider clock)
        {
            List<string> reported = new();
            this.clock = clock;
            this.catalog.Dispose();
            this.catalog = new ArchiveCatalog(clock, (path, _) =>
            {
                lock(reported)
                {
                    reported.Add(path);
                }
            }, NullLogger.Instance, CachedDatabentoClientOptions.DefaultArchiveIndexMemoryBudget);
            return reported;
        }

        private static async IAsyncEnumerable<T> ToAsync<T>(IEnumerable<T> items)
        {
            foreach(T item in items)
            {
                await Task.Yield();
                yield return item;
            }
        }

        private ArchiveCatalog CreateCatalog(long memoryBudgetBytes, int maxOpenFiles = OpenArchiveFiles.DefaultMaxOpenFiles)
        {
            return new ArchiveCatalog(this.clock, (path, ex) => Interlocked.Increment(ref this.unreadableReports), NullLogger.Instance, memoryBudgetBytes, maxOpenFiles: maxOpenFiles);
        }

        /// <summary>
        /// Writes the full DbnPack file of the SPXW options' CBBO archive of October 2026
        /// </summary>
        /// <returns>The file's path</returns>
        private async Task<string> WriteDbnPackFileAsync(params ArchiveSymbolDay<ICbboRecord>[] symbolDays)
        {
            ArchiveFileIdentity identity = new(CacheFixture.Opra, CacheFixture.Cbbo, "SPXW.OPT", 2026, 10, "UTC", FullBuiltUtc, 0, ArchiveFormat.DbnPack);
            string path = Path.Combine(this.cache.CbboDirectory, identity.FileName);
            Directory.CreateDirectory(this.cache.CbboDirectory);
            await using(FileStream dbnPackStream = File.Create(path))
            {
                await DbnPackArchive.WriteAsync(dbnPackStream, DayFileFormats.Cbbo1Min, identity, DbnBlockOrder.BySymbolThenDay, ToAsync(symbolDays), CancellationToken.None);
            }

            return path;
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

        /// <summary>
        /// Writes the full file of one group-month, from January 2020 on, with one symbol-day of one record
        /// </summary>
        private string WriteMonthFile(int month)
        {
            DateTime date = MonthDate(month);
            ArchiveFileIdentity identity = new(CacheFixture.Opra, CacheFixture.Cbbo, "SPXW.OPT", date.Year, date.Month, "UTC", date.AddMonths(1));
            return ArchiveTestRecords.WriteFile(
                Schema,
                this.cache.MonthDirectory(CacheFixture.Opra, CacheFixture.Cbbo, date.Year, date.Month),
                identity,
                new ArchiveSymbolDay<ICbboRecord>(Call, date, CacheFixture.CreateCbboRecords(1)));
        }

        /// <summary>
        /// Writes the full DbnPack file of one group-month, from January 2020 on, with one symbol-day of 20 records
        /// </summary>
        private async Task WriteDbnPackMonthFileAsync(int month)
        {
            DateTime date = MonthDate(month);
            ArchiveFileIdentity identity = new(CacheFixture.Opra, CacheFixture.Cbbo, "SPXW.OPT", date.Year, date.Month, "UTC", date.AddMonths(1), 0, ArchiveFormat.DbnPack);
            string directory = this.cache.MonthDirectory(CacheFixture.Opra, CacheFixture.Cbbo, date.Year, date.Month);
            Directory.CreateDirectory(directory);
            await using(FileStream dbnPackStream = File.Create(Path.Combine(directory, identity.FileName)))
            {
                await DbnPackArchive.WriteAsync(
                    dbnPackStream,
                    DayFileFormats.Cbbo1Min,
                    identity,
                    DbnBlockOrder.BySymbolThenDay,
                    ToAsync(new[] { new ArchiveSymbolDay<ICbboRecord>(Call, date, CacheFixture.CreateCbboRecords(20)) }),
                    CancellationToken.None);
            }
        }

        private async Task ReadMonthAsync(int month)
        {
            Assert.AreEqual(1, (await this.ReadAsync(Call, MonthDate(month))).Length);
        }

        private void UseCatalog(long memoryBudgetBytes, int maxOpenFiles = OpenArchiveFiles.DefaultMaxOpenFiles)
        {
            this.catalog.Dispose();
            this.catalog = this.CreateCatalog(memoryBudgetBytes, maxOpenFiles);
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
