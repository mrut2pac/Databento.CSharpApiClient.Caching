// Ignore Spelling: Cbbo Mbp

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.Caching.Client;
using Databento.CSharpApiClient.Caching.UnitTests.Archive;
using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using static Databento.CSharpApiClient.Caching.UnitTests.Client.CachedClientFixture;

namespace Databento.CSharpApiClient.Caching.UnitTests.Client
{
    /// <summary>
    /// Where the store reads and saves a symbol-day: its day file in the day folder, then the archive.
    /// A month folder's archive listing taken earlier in a call, and a compaction that absorbs one of the call's day files before the call reaches it:
    /// the day is still found, since the folder changed under the miss.
    /// </summary>
    [TestClass]
    public sealed class SymbolDayStoreTests
    {
        private const string Future = "ESZ6";

        private static readonly DateTime NovemberBuild = new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);

        /// <summary>
        /// The order-book schema the store reads, though the client serves it no call yet
        /// </summary>
        private static readonly CachedSchema<IMbp10Record, Mbp10RecordDbn> Mbp10Schema = new(
            DayFileFormats.Mbp10,
            (record, symbol) => record.Symbol = symbol,
            (_, _) => throw new NotSupportedException("No download in these tests."));

        [TestMethod]
        public async Task ReadAsync_DayFileCompactedIntoADeltaAfterTheCallListedTheArchive_ServesTheDayFromTheDelta()
        {
            using(CacheFixture cache = new())
            using(ArchiveCatalog catalog = new(TimeProvider.System, (_, _) => { }, NullLogger.Instance, CachedDatabentoClientOptions.DefaultArchiveIndexMemoryBudget))
            {
                SymbolDayStore store = new(cache.Root, CacheMetadata.UtcCutoff, catalog, NullLogger.Instance);
                cache.WriteCbboFile(NovemberBuild, 0, new ArchiveSymbolDay<ICbboRecord>(Call, Day, new ICbboRecord[] { Cbbo(Call, Day, 1) }));
                string putDayFile = cache.SaveDayFile(CacheFixture.Opra, CacheFixture.Cbbo, Put, Day, Cbbo(Put, Day, 2));
                CacheMonthFolder folder = store.GetMonthFolder(CacheFixture.Opra, CacheFixture.Cbbo, Day);
                Assert.IsNotNull(await store.ReadAsync(CachedSchemas.Cbbo1Min, folder, Call, Day, CancellationToken.None));

                // what a compaction does: the delta first, then the day file it absorbed goes
                cache.WriteCbboFile(NovemberBuild, 1, new ArchiveSymbolDay<ICbboRecord>(Put, Day, new ICbboRecord[] { Cbbo(Put, Day, 2) }));
                File.Delete(putDayFile);
                ICbboRecord[] served = await store.ReadAsync(CachedSchemas.Cbbo1Min, folder, Put, Day, CancellationToken.None);

                CollectionAssert.AreEqual(ReceivedTimes(Cbbo(Put, Day, 2)), ReceivedTimes(served));
            }
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task ReadAsync_DayFileAnotherProcessHolds_ServesItOnceReleasedOrThrowsRatherThanReadingTheDayAsNotCached(bool releasedAtTheFirstWait)
        {
            using(CacheFixture cache = new())
            using(ArchiveCatalog catalog = new(TimeProvider.System, (_, _) => { }, NullLogger.Instance, CachedDatabentoClientOptions.DefaultArchiveIndexMemoryBudget))
            {
                FakeTimeProvider clock = new(NovemberBuild);
                SymbolDayStore store = new(cache.Root, CacheMetadata.UtcCutoff, catalog, NullLogger.Instance, clock: clock);
                string dayFile = cache.SaveDayFile(CacheFixture.Opra, CacheFixture.Cbbo, Put, Day, Cbbo(Put, Day, 2));
                CacheMonthFolder folder = store.GetMonthFolder(CacheFixture.Opra, CacheFixture.Cbbo, Day);
                FileStream held = new(dayFile, FileMode.Open, FileAccess.Read, FileShare.None);
                if(releasedAtTheFirstWait)
                {
                    clock.OnWait = _ => held.Dispose();
                }

                try
                {
                    if(releasedAtTheFirstWait)
                    {
                        CollectionAssert.AreEqual(ReceivedTimes(Cbbo(Put, Day, 2)), ReceivedTimes(await store.ReadAsync(CachedSchemas.Cbbo1Min, folder, Put, Day, CancellationToken.None)));
                    }
                    else
                    {
                        await Assert.ThrowsExceptionAsync<IOException>(() => store.ReadAsync(CachedSchemas.Cbbo1Min, folder, Put, Day, CancellationToken.None), "a held day file is not a missing one");
                    }
                }
                finally
                {
                    held.Dispose();
                }

                Assert.IsTrue(File.Exists(dayFile));
            }
        }

        [TestMethod]
        public async Task ReadAsync_DayUnpackedAfterTheCallMissedItsDayFile_ServesItsNewDayFile()
        {
            // what an unpack does: the day file first, then the archive it came from goes
            using(CacheFixture cache = new())
            using(ArchiveCatalog catalog = new(TimeProvider.System, (_, _) => { }, NullLogger.Instance, CachedDatabentoClientOptions.DefaultArchiveIndexMemoryBudget))
            {
                SymbolDayStore store = new(cache.Root, CacheMetadata.UtcCutoff, catalog, NullLogger.Instance);
                string archive = cache.WriteCbboFile(NovemberBuild, 0, new ArchiveSymbolDay<ICbboRecord>(Put, Day, new ICbboRecord[] { Cbbo(Put, Day, 2) }));
                CacheMonthFolder folder = store.GetMonthFolder(CacheFixture.Opra, CacheFixture.Cbbo, Day);

                // the read finds no day file; the unpack then writes it and retires the archive before the read lists the folder
                store.DayFileMissed = () =>
                {
                    store.DayFileMissed = null;
                    cache.SaveDayFile(CacheFixture.Opra, CacheFixture.Cbbo, Put, Day, Cbbo(Put, Day, 2));
                    File.Delete(archive);
                };
                ICbboRecord[] served = await store.ReadAsync(CachedSchemas.Cbbo1Min, folder, Put, Day, CancellationToken.None);

                CollectionAssert.AreEqual(ReceivedTimes(Cbbo(Put, Day, 2)), ReceivedTimes(served));
            }
        }

        [TestMethod]
        public async Task ContainsAsync_DayFileCompactedIntoADeltaAfterTheCallListedTheArchive_FindsTheDay()
        {
            using(CacheFixture cache = new())
            using(ArchiveCatalog catalog = new(TimeProvider.System, (_, _) => { }, NullLogger.Instance, CachedDatabentoClientOptions.DefaultArchiveIndexMemoryBudget))
            {
                SymbolDayStore store = new(cache.Root, CacheMetadata.UtcCutoff, catalog, NullLogger.Instance);
                cache.WriteCbboFile(NovemberBuild, 0, new ArchiveSymbolDay<ICbboRecord>(Call, Day, new ICbboRecord[] { Cbbo(Call, Day, 1) }));
                string putDayFile = cache.SaveDayFile(CacheFixture.Opra, CacheFixture.Cbbo, Put, Day, Cbbo(Put, Day, 2));
                CacheMonthFolder folder = store.GetMonthFolder(CacheFixture.Opra, CacheFixture.Cbbo, Day);
                Assert.IsTrue(await store.ContainsAsync(CachedSchemas.Cbbo1Min, folder, Call, Day));

                cache.WriteCbboFile(NovemberBuild, 1, new ArchiveSymbolDay<ICbboRecord>(Put, Day, new ICbboRecord[] { Cbbo(Put, Day, 2) }));
                File.Delete(putDayFile);

                Assert.IsTrue(await store.ContainsAsync(CachedSchemas.Cbbo1Min, folder, Put, Day, strict: true));
            }
        }

        [TestMethod]
        public async Task ReadAsync_AnotherRequestListedTheChangedFolderAfterThisOne_ServesTheDayTheChangeAdded()
        {
            using(CacheFixture cache = new())
            using(ArchiveCatalog catalog = new(TimeProvider.System, (_, _) => { }, NullLogger.Instance, CachedDatabentoClientOptions.DefaultArchiveIndexMemoryBudget))
            {
                SymbolDayStore store = new(cache.Root, CacheMetadata.UtcCutoff, catalog, NullLogger.Instance);
                cache.WriteCbboFile(NovemberBuild, 0, new ArchiveSymbolDay<ICbboRecord>(Call, Day, new ICbboRecord[] { Cbbo(Call, Day, 1) }));
                Directory.SetLastWriteTimeUtc(cache.CbboDirectory, DateTime.UtcNow.AddHours(-2));
                CacheMonthFolder first = store.GetMonthFolder(CacheFixture.Opra, CacheFixture.Cbbo, Day);
                Assert.IsNotNull(await store.ReadAsync(CachedSchemas.Cbbo1Min, first, Call, Day, CancellationToken.None));

                // a compaction adds the day, and a second request lists the folder before the first one misses it
                cache.WriteCbboFile(NovemberBuild, 1, new ArchiveSymbolDay<ICbboRecord>(Put, Day, new ICbboRecord[] { Cbbo(Put, Day, 2) }));
                Directory.SetLastWriteTimeUtc(cache.CbboDirectory, DateTime.UtcNow.AddHours(-1));
                CacheMonthFolder second = store.GetMonthFolder(CacheFixture.Opra, CacheFixture.Cbbo, Day);
                Assert.IsNotNull(await store.ReadAsync(CachedSchemas.Cbbo1Min, second, Put, Day, CancellationToken.None));
                ICbboRecord[] served = await store.ReadAsync(CachedSchemas.Cbbo1Min, first, Put, Day, CancellationToken.None);

                CollectionAssert.AreEqual(ReceivedTimes(Cbbo(Put, Day, 2)), ReceivedTimes(served));
                Assert.AreEqual(2, store.MonthFolderListingCount);
            }
        }

        [TestMethod]
        public async Task ContainsAsync_StrictAndAnotherRequestListedANewDeltaAfterThisOne_FindsTheDayWithoutThrowing()
        {
            using(CacheFixture cache = new())
            using(ArchiveCatalog catalog = new(TimeProvider.System, (_, _) => { }, NullLogger.Instance, CachedDatabentoClientOptions.DefaultArchiveIndexMemoryBudget))
            {
                SymbolDayStore store = new(cache.Root, CacheMetadata.UtcCutoff, catalog, NullLogger.Instance);
                cache.WriteCbboFile(NovemberBuild, 0, new ArchiveSymbolDay<ICbboRecord>(Call, Day, new ICbboRecord[] { Cbbo(Call, Day, 1) }));
                Directory.SetLastWriteTimeUtc(cache.CbboDirectory, DateTime.UtcNow.AddHours(-2));
                CacheMonthFolder first = store.GetMonthFolder(CacheFixture.Opra, CacheFixture.Cbbo, Day);
                Assert.IsTrue(await store.ContainsAsync(CachedSchemas.Cbbo1Min, first, Call, Day, strict: true));

                cache.WriteCbboFile(NovemberBuild, 1, new ArchiveSymbolDay<ICbboRecord>(Put, Day, new ICbboRecord[] { Cbbo(Put, Day, 2) }));
                Directory.SetLastWriteTimeUtc(cache.CbboDirectory, DateTime.UtcNow.AddHours(-1));
                CacheMonthFolder second = store.GetMonthFolder(CacheFixture.Opra, CacheFixture.Cbbo, Day);
                Assert.IsTrue(await store.ContainsAsync(CachedSchemas.Cbbo1Min, second, Put, Day, strict: true));

                Assert.IsTrue(await store.ContainsAsync(CachedSchemas.Cbbo1Min, first, Put, Day, strict: true));
            }
        }

        [TestMethod]
        public async Task ReadAsync_DayNotCachedInAFolderUnchangedSinceItWasListed_ListsItOnce()
        {
            using(CacheFixture cache = new())
            using(ArchiveCatalog catalog = new(TimeProvider.System, (_, _) => { }, NullLogger.Instance, CachedDatabentoClientOptions.DefaultArchiveIndexMemoryBudget))
            {
                SymbolDayStore store = new(cache.Root, CacheMetadata.UtcCutoff, catalog, NullLogger.Instance);
                cache.WriteCbboFile(NovemberBuild, 0, new ArchiveSymbolDay<ICbboRecord>(Call, Day, new ICbboRecord[] { Cbbo(Call, Day, 1) }));
                Directory.SetLastWriteTimeUtc(cache.CbboDirectory, DateTime.UtcNow.AddHours(-1));
                CacheMonthFolder folder = store.GetMonthFolder(CacheFixture.Opra, CacheFixture.Cbbo, Day);

                Assert.IsNull(await store.ReadAsync(CachedSchemas.Cbbo1Min, folder, Put, Day, CancellationToken.None));
                Assert.IsNull(await store.ReadAsync(CachedSchemas.Cbbo1Min, folder, Put, Day.AddDays(1), CancellationToken.None));
                Assert.AreEqual(1, store.MonthFolderListingCount);
            }
        }

        [TestMethod]
        public async Task ReadAsync_MonthFolderCannotBeListed_Throws()
        {
            using(CacheFixture cache = new())
            using(ArchiveCatalog catalog = new(TimeProvider.System, (_, _) => { }, NullLogger.Instance, CachedDatabentoClientOptions.DefaultArchiveIndexMemoryBudget))
            {
                SymbolDayStore store = new(cache.Root, CacheMetadata.UtcCutoff, catalog, NullLogger.Instance);
                // Windows: a file where the month folder should be fails its listing; elsewhere that reads as no folder, so the folder's
                // permissions are taken away instead, as for a folder this process is denied
                if(OperatingSystem.IsWindows())
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(cache.CbboDirectory));
                    File.WriteAllText(cache.CbboDirectory, string.Empty);
                }
                else
                {
                    Directory.CreateDirectory(cache.CbboDirectory);
                    File.SetUnixFileMode(cache.CbboDirectory, UnixFileMode.None);
                }

                CacheMonthFolder folder = store.GetMonthFolder(CacheFixture.Opra, CacheFixture.Cbbo, Day);
                Exception thrown = null;
                try
                {
                    if(!OperatingSystem.IsWindows() && Directory.GetFiles(cache.CbboDirectory) != null)
                    {
                        Assert.Inconclusive("The process can list a folder with no permissions, as root can: the denied folder cannot be made here.");
                    }
                }
                catch(UnauthorizedAccessException)
                {
                    // the folder is denied, as the test needs
                }

                try
                {
                    await store.ReadAsync(CachedSchemas.Cbbo1Min, folder, Call, Day, CancellationToken.None);
                }
                catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException)
                {
                    thrown = ex;
                }
                finally
                {
                    if(!OperatingSystem.IsWindows())
                    {
                        File.SetUnixFileMode(cache.CbboDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    }
                }

                Assert.IsNotNull(thrown, "a month folder that cannot be listed fails the read rather than reading as not cached");
                Assert.IsNotInstanceOfType(thrown, typeof(DirectoryNotFoundException));
            }
        }

        [TestMethod]
        public async Task SaveAsync_Day_WritesADbnDayFileInItsDayFolder()
        {
            using(CacheFixture cache = new())
            using(ArchiveCatalog catalog = new(TimeProvider.System, (_, _) => { }, NullLogger.Instance, CachedDatabentoClientOptions.DefaultArchiveIndexMemoryBudget))
            {
                SymbolDayStore store = new(cache.Root, CacheMetadata.UtcCutoff, catalog, NullLogger.Instance);

                Assert.IsTrue(await store.SaveAsync(DayFileFormats.Cbbo1Min, CacheFixture.Opra, Call, Day, ToDbn(Cbbo(Call, Day, 1)), false, CancellationToken.None));

                string path = Path.Combine(cache.CbboDirectory, "16", "SPXW%20%20261016C06600000_2026-10-16.UTC.dbn.zst");
                CollectionAssert.AreEqual(new[] { path }, cache.DayFiles(cache.CbboDirectory));
                CollectionAssert.AreEqual(ReceivedTimes(Cbbo(Call, Day, 1)), ReceivedTimes(await DayFile.ReadAsync(path, DayFileFormats.Cbbo1Min, CancellationToken.None)));
            }
        }

        [TestMethod]
        public async Task ReadAsync_JsonDayFileOfBefore1_7Only_IsNotCached()
        {
            using(CacheFixture cache = new())
            using(ArchiveCatalog catalog = new(TimeProvider.System, (_, _) => { }, NullLogger.Instance, CachedDatabentoClientOptions.DefaultArchiveIndexMemoryBudget))
            {
                SymbolDayStore store = new(cache.Root, CacheMetadata.UtcCutoff, catalog, NullLogger.Instance);
                string jsonDayFile = cache.WriteJsonDayFile(Call, Day);
                CacheMonthFolder folder = store.GetMonthFolder(CacheFixture.Opra, CacheFixture.Cbbo, Day);

                Assert.IsNull(await store.ReadAsync(CachedSchemas.Cbbo1Min, folder, Call, Day, CancellationToken.None));
                Assert.IsFalse(await store.ContainsAsync(CachedSchemas.Cbbo1Min, folder, Call, Day));
                Assert.IsTrue(File.Exists(jsonDayFile), "left as it is");
            }
        }

        [TestMethod]
        public async Task SaveAsync_RecordDbnCannotHold_SavesNothingAndLogsAWarning()
        {
            using(CacheFixture cache = new())
            using(ArchiveCatalog catalog = new(TimeProvider.System, (_, _) => { }, NullLogger.Instance, CachedDatabentoClientOptions.DefaultArchiveIndexMemoryBudget))
            {
                FakeLogger logger = new();
                SymbolDayStore store = new(cache.Root, CacheMetadata.UtcCutoff, catalog, logger);
                CbboRecordDbn record = ToDbn(Cbbo(Call, Day, 1))[0];
                record.Price = double.PositiveInfinity;

                Assert.IsFalse(await store.SaveAsync(DayFileFormats.Cbbo1Min, CacheFixture.Opra, Call, Day, new[] { record }, false, CancellationToken.None));

                Assert.AreEqual(
                    0,
                    Directory.Exists(cache.CbboDirectory) ? Directory.GetFiles(cache.CbboDirectory, "*", SearchOption.AllDirectories).Length : 0,
                    "neither a day file nor its temporary file");
                StringAssert.Contains(logger.Find(LogLevel.Warning, "DBN cannot hold").Single().Message, "SPXW  261016C06600000 2026-10-16 cbbo-1m is served but not saved");
            }
        }

        [TestMethod]
        public async Task SaveAsync_OrderBookDay_WritesADbnDayFileThatIsServed()
        {
            using(CacheFixture cache = new())
            using(ArchiveCatalog catalog = new(TimeProvider.System, (_, _) => { }, NullLogger.Instance, CachedDatabentoClientOptions.DefaultArchiveIndexMemoryBudget))
            {
                SymbolDayStore store = new(cache.Root, CacheMetadata.UtcCutoff, catalog, NullLogger.Instance);

                Assert.IsTrue(await store.SaveAsync(DayFileFormats.Mbp10, Datasets.GlbxMdp3, Future, Day, Mbp10ReceivedAt(13, 14), true, CancellationToken.None));

                string path = DayFileName.GetPath(Mbp10Directory(cache), Future, Day, CacheMetadata.UtcCutoff, DbnDayFile.Extension);
                CollectionAssert.AreEqual(new[] { path }, cache.DayFiles(Mbp10Directory(cache)));
                CacheMonthFolder folder = store.GetMonthFolder(Datasets.GlbxMdp3, Schema.Mbp10, Day);
                Assert.AreEqual(2, (await store.ReadAsync(Mbp10Schema, folder, Future, Day, CancellationToken.None)).Length);
                Assert.IsTrue(await store.ContainsAsync(Mbp10Schema, folder, Future, Day));
            }
        }

        [TestMethod]
        public async Task ReadAsync_DbnDayFileThatCannotBeParsed_IsDeletedAndTheDayNotCached()
        {
            using(CacheFixture cache = new())
            using(ArchiveCatalog catalog = new(TimeProvider.System, (_, _) => { }, NullLogger.Instance, CachedDatabentoClientOptions.DefaultArchiveIndexMemoryBudget))
            {
                SymbolDayStore store = new(cache.Root, CacheMetadata.UtcCutoff, catalog, NullLogger.Instance);
                string dbnDayPath = await WriteMbp10DayFileAsync(cache, DbnDayFile.Extension, 2);
                await File.WriteAllBytesAsync(dbnDayPath, new byte[64]);
                CacheMonthFolder folder = store.GetMonthFolder(Datasets.GlbxMdp3, Schema.Mbp10, Day);

                Assert.IsNull(await store.ReadAsync(Mbp10Schema, folder, Future, Day, CancellationToken.None));
                Assert.IsFalse(File.Exists(dbnDayPath));
            }
        }

        [TestMethod]
        public async Task ReadAsync_RangeOfAnOrderBookDayFile_ServesTheSlicesItCovers()
        {
            using(CacheFixture cache = new())
            using(ArchiveCatalog catalog = new(TimeProvider.System, (_, _) => { }, NullLogger.Instance, CachedDatabentoClientOptions.DefaultArchiveIndexMemoryBudget))
            {
                SymbolDayStore store = new(cache.Root, CacheMetadata.UtcCutoff, catalog, NullLogger.Instance);
                await store.SaveAsync(DayFileFormats.Mbp10, Datasets.GlbxMdp3, Future, Day, Mbp10ReceivedAt(13, 14, 15), false, CancellationToken.None);
                CacheMonthFolder folder = store.GetMonthFolder(Datasets.GlbxMdp3, Schema.Mbp10, Day);
                DateTime midnight = DateTime.SpecifyKind(Day, DateTimeKind.Utc);

                IMbp10Record[] served = await store.ReadAsync(Mbp10Schema, folder, Future, Day, CancellationToken.None, range: new ArchiveTimeRange(midnight.AddHours(14), midnight.AddHours(14.5)));

                CollectionAssert.AreEqual(new DateTime?[] { midnight.AddHours(14) }, served.Select(record => record.TsReceivedUtc).ToArray());
            }
        }

        private static CbboRecordDbn[] ToDbn(params ICbboRecord[] records)
        {
            return records.Select(DayFileFormats.Cbbo1Min.RecordSchema.ToRecord).ToArray();
        }

        private static string Mbp10Directory(CacheFixture cache)
        {
            return DayFileName.GetMonthDirectory(cache.Root, Datasets.GlbxMdp3, Schema.Mbp10, Day.Year, Day.Month);
        }

        /// <summary>
        /// Gets fully populated 10-level records of the day, received the given hours into it
        /// </summary>
        private static Mbp10RecordDbn[] Mbp10ReceivedAt(params double[] hours)
        {
            Mbp10RecordDbn[] records = Enumerable.Range(1, hours.Length).Select(ArchiveTestRecords.CreateFullyPopulated<Mbp10RecordDbn>).ToArray();
            for(int i = 0; i < records.Length; ++i)
            {
                records[i].TsReceivedUtc = DateTime.SpecifyKind(Day, DateTimeKind.Utc).AddHours(hours[i]);
            }

            return records;
        }

        /// <summary>
        /// Writes a day file of the order-book day of the extension given, holding as many records as given
        /// </summary>
        private static async Task<string> WriteMbp10DayFileAsync(CacheFixture cache, string extension, int recordCount)
        {
            string path = DayFileName.GetPath(Mbp10Directory(cache), Future, Day, CacheMetadata.UtcCutoff, extension);
            await DayFile.WriteAsync(
                path,
                DayFileFormats.Mbp10,
                Datasets.GlbxMdp3,
                Future,
                Day,
                Mbp10ReceivedAt(Enumerable.Range(10, recordCount).Select(hour => (double)hour).ToArray()),
                overwrite: true,
                CancellationToken.None);
            return path;
        }
    }
}
