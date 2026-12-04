// Ignore Spelling: Cbbo

using System;
using System.IO;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.DataModel;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static Databento.CSharpApiClient.Caching.UnitTests.Client.CachedClientFixture;

namespace Databento.CSharpApiClient.Caching.UnitTests.Client
{
    /// <summary>
    /// A read opens a day file by its name and lists a month folder's archive files only when the archive is needed, so the time a read takes
    /// does not grow with the number of day files in its folder. The listing is kept across calls and taken again once the folder's
    /// last-write time moves, as a compaction or an unpack moves it, or while a change could still share the listing's timestamp.
    /// </summary>
    [TestClass]
    public sealed class CachedDatabentoClientListingTests
    {
        private static readonly DateTime NovemberBuild = new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);

        [TestMethod]
        public async Task GetCbbo1mAsync_DaysInDayFiles_ListsNoMonthFolder()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                fixture.Cache.SaveDayFile(CacheFixture.Opra, CacheFixture.Cbbo, Call, Day, Cbbo(Call, Day, 1));
                fixture.Cache.SaveDayFile(CacheFixture.Opra, CacheFixture.Cbbo, Put, Day, Cbbo(Put, Day, 2));

                ICbboRecord[] call = await client.GetCbbo1mAsync(Datasets.OpraPillar, new[] { Call }, DayStart, DayEnd, CacheMode.CacheOnly);
                ICbboRecord[] put = await client.GetCbbo1mAsync(Datasets.OpraPillar, new[] { Put }, DayStart, DayEnd, CacheMode.CacheOnly);

                CollectionAssert.AreEqual(ReceivedTimes(Cbbo(Call, Day, 1)), ReceivedTimes(call));
                CollectionAssert.AreEqual(ReceivedTimes(Cbbo(Put, Day, 2)), ReceivedTimes(put));
                Assert.AreEqual(0, client.MonthFolderListingCount);
            }
        }

        [TestMethod]
        public async Task GetCbbo1mAsync_TwoArchivedSymbolsInOneCall_ListsTheMonthFolderOnce()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                fixture.Cache.WriteCbboFile(
                    NovemberBuild,
                    0,
                    new ArchiveSymbolDay<ICbboRecord>(Call, Day, new ICbboRecord[] { Cbbo(Call, Day, 1) }),
                    new ArchiveSymbolDay<ICbboRecord>(Put, Day, new ICbboRecord[] { Cbbo(Put, Day, 2) }));

                ICbboRecord[] served = await client.GetCbbo1mAsync(Datasets.OpraPillar, new[] { Call, Put }, DayStart, DayEnd, CacheMode.CacheOnly);

                Assert.AreEqual(2, served.Length);
                Assert.AreEqual(1, client.MonthFolderListingCount);
            }
        }

        [TestMethod]
        public async Task GetCbbo1mAsync_ArchiveFileAddedAfterTheFolderWasListed_ServesTheDayFromIt()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                fixture.Cache.WriteCbboFile(NovemberBuild, 0, new ArchiveSymbolDay<ICbboRecord>(Call, Day, new ICbboRecord[] { Cbbo(Call, Day, 1) }));
                await client.GetCbbo1mAsync(Datasets.OpraPillar, new[] { Call }, DayStart, DayEnd, CacheMode.CacheOnly);

                fixture.Cache.WriteCbboFile(NovemberBuild, 1, new ArchiveSymbolDay<ICbboRecord>(Put, Day, new ICbboRecord[] { Cbbo(Put, Day, 2) }));
                ICbboRecord[] served = await client.GetCbbo1mAsync(Datasets.OpraPillar, new[] { Put }, DayStart, DayEnd, CacheMode.CacheOnly);

                CollectionAssert.AreEqual(ReceivedTimes(Cbbo(Put, Day, 2)), ReceivedTimes(served));
                Assert.AreEqual(2, client.MonthFolderListingCount);
            }
        }

        [TestMethod]
        public async Task GetCbbo1mAsync_ArchivedDaysInCallsOfAnUnchangedFolder_ListsTheMonthFolderOnce()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                fixture.Cache.WriteCbboFile(
                    NovemberBuild,
                    0,
                    new ArchiveSymbolDay<ICbboRecord>(Call, Day, new ICbboRecord[] { Cbbo(Call, Day, 1) }),
                    new ArchiveSymbolDay<ICbboRecord>(Put, Day, new ICbboRecord[] { Cbbo(Put, Day, 2) }));
                Directory.SetLastWriteTimeUtc(fixture.Cache.CbboDirectory, DateTime.UtcNow.AddHours(-1));

                ICbboRecord[] call = await client.GetCbbo1mAsync(Datasets.OpraPillar, new[] { Call }, DayStart, DayEnd, CacheMode.CacheOnly);
                ICbboRecord[] put = await client.GetCbbo1mAsync(Datasets.OpraPillar, new[] { Put }, DayStart, DayEnd, CacheMode.CacheOnly);
                ICbboRecord[] callAgain = await client.GetCbbo1mAsync(Datasets.OpraPillar, new[] { Call }, DayStart, DayEnd, CacheMode.CacheOnly);

                CollectionAssert.AreEqual(ReceivedTimes(Cbbo(Call, Day, 1)), ReceivedTimes(call));
                CollectionAssert.AreEqual(ReceivedTimes(Cbbo(Put, Day, 2)), ReceivedTimes(put));
                CollectionAssert.AreEqual(ReceivedTimes(Cbbo(Call, Day, 1)), ReceivedTimes(callAgain));
                Assert.AreEqual(1, client.MonthFolderListingCount);
            }
        }

        [TestMethod]
        public async Task EnsureCachedAsync_ArchivedDaysInTwoCallsOfAnUnchangedFolder_ListsTheMonthFolderOnce()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                fixture.Cache.WriteCbboFile(
                    NovemberBuild,
                    0,
                    new ArchiveSymbolDay<ICbboRecord>(Call, Day, new ICbboRecord[] { Cbbo(Call, Day, 1) }),
                    new ArchiveSymbolDay<ICbboRecord>(Put, Day, new ICbboRecord[] { Cbbo(Put, Day, 2) }));
                Directory.SetLastWriteTimeUtc(fixture.Cache.CbboDirectory, DateTime.UtcNow.AddHours(-1));

                EnsureCachedReport first = await client.EnsureCachedAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call }, DayStart, DayEnd);
                EnsureCachedReport second = await client.EnsureCachedAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Put }, DayStart, DayEnd);

                Assert.AreEqual(1, first.AlreadyCached);
                Assert.AreEqual(1, second.AlreadyCached);
                Assert.AreEqual(0, fixture.Databento.TimeseriesRequests.Count);
                Assert.AreEqual(1, client.MonthFolderListingCount);
            }
        }

        [TestMethod]
        public async Task GetCbbo1mAsync_FolderListedWithinTheTimestampResolutionOfItsLastChange_ListsItAgainAndFindsAFileAddedInTheSameTick()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                fixture.Cache.WriteCbboFile(NovemberBuild, 0, new ArchiveSymbolDay<ICbboRecord>(Call, Day, new ICbboRecord[] { Cbbo(Call, Day, 1) }));
                // ahead of the clock, so the listing is within the resolution of the change however slowly the test runs
                DateTime lastChange = DateTime.UtcNow.AddMinutes(1);
                Directory.SetLastWriteTimeUtc(fixture.Cache.CbboDirectory, lastChange);
                await client.GetCbbo1mAsync(Datasets.OpraPillar, new[] { Call }, DayStart, DayEnd, CacheMode.CacheOnly);

                // a second change the folder's last-write time cannot tell from the first
                fixture.Cache.WriteCbboFile(NovemberBuild, 1, new ArchiveSymbolDay<ICbboRecord>(Put, Day, new ICbboRecord[] { Cbbo(Put, Day, 2) }));
                Directory.SetLastWriteTimeUtc(fixture.Cache.CbboDirectory, lastChange);
                ICbboRecord[] served = await client.GetCbbo1mAsync(Datasets.OpraPillar, new[] { Put }, DayStart, DayEnd, CacheMode.CacheOnly);

                CollectionAssert.AreEqual(ReceivedTimes(Cbbo(Put, Day, 2)), ReceivedTimes(served));
                Assert.AreEqual(2, client.MonthFolderListingCount);
            }
        }

        [TestMethod]
        public async Task GetCbbo1mAsync_CompactionBetweenTwoCalls_ListsTheFolderAgainAndServesTheNewVersion()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                fixture.Cache.WriteCbboFile(NovemberBuild, 0, new ArchiveSymbolDay<ICbboRecord>(Call, Day, new ICbboRecord[] { Cbbo(Call, Day, 1) }));
                Directory.SetLastWriteTimeUtc(fixture.Cache.CbboDirectory, DateTime.UtcNow.AddHours(-1));
                await client.GetCbbo1mAsync(Datasets.OpraPillar, new[] { Call }, DayStart, DayEnd, CacheMode.CacheOnly);
                Assert.AreEqual(1, client.MonthFolderListingCount);

                fixture.Cache.SaveDayFile(CacheFixture.Opra, CacheFixture.Cbbo, Put, Day, Cbbo(Put, Day, 2));
                ArchiveCompactionReport report = await new DatabentoArchiveCompactor(fixture.Cache.CreateOptions(fixture.Clock)).CompactAsync();
                ICbboRecord[] served = await client.GetCbbo1mAsync(Datasets.OpraPillar, new[] { Put }, DayStart, DayEnd, CacheMode.CacheOnly);

                Assert.AreEqual(1, report.DayFilesDeleted);
                Assert.IsFalse(File.Exists(fixture.DayFilePath(CacheFixture.Cbbo, Put, Day)));
                CollectionAssert.AreEqual(ReceivedTimes(Cbbo(Put, Day, 2)), ReceivedTimes(served));
                Assert.AreEqual(2, client.MonthFolderListingCount);
            }
        }

        [TestMethod]
        public async Task GetCbbo1mAsync_NewerVersionPublishedBetweenTwoCallsWhileTheOlderIsStillThere_ServesTheNewerVersion()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                fixture.Cache.WriteCbboFile(NovemberBuild, 0, new ArchiveSymbolDay<ICbboRecord>(Call, Day, new ICbboRecord[] { Cbbo(Call, Day, 1) }));
                Directory.SetLastWriteTimeUtc(fixture.Cache.CbboDirectory, DateTime.UtcNow.AddHours(-2));
                await client.GetCbbo1mAsync(Datasets.OpraPillar, new[] { Call }, DayStart, DayEnd, CacheMode.CacheOnly);

                // a rebuild whose retire of the older file has not happened yet
                fixture.Cache.WriteCbboFile(NovemberBuild.AddHours(1), 0, new ArchiveSymbolDay<ICbboRecord>(Call, Day, new ICbboRecord[] { Cbbo(Call, Day, 3) }));
                Directory.SetLastWriteTimeUtc(fixture.Cache.CbboDirectory, DateTime.UtcNow.AddHours(-1));
                ICbboRecord[] served = await client.GetCbbo1mAsync(Datasets.OpraPillar, new[] { Call }, DayStart, DayEnd, CacheMode.CacheOnly);

                CollectionAssert.AreEqual(ReceivedTimes(Cbbo(Call, Day, 3)), ReceivedTimes(served));
                Assert.AreEqual(2, client.MonthFolderListingCount);
            }
        }

        [TestMethod]
        public async Task GetCbbo1mAsync_UnpackBetweenTwoCalls_ListsTheFolderAgainAndFindsTheArchiveRetired()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                fixture.Cache.WriteCbboFile(NovemberBuild, 0, new ArchiveSymbolDay<ICbboRecord>(Call, Day, new ICbboRecord[] { Cbbo(Call, Day, 1) }));
                Directory.SetLastWriteTimeUtc(fixture.Cache.CbboDirectory, DateTime.UtcNow.AddHours(-1));
                await client.GetCbbo1mAsync(Datasets.OpraPillar, new[] { Call }, DayStart, DayEnd, CacheMode.CacheOnly);

                await new DatabentoArchiveUnpacker(new ArchiveUnpackerOptions { CacheRoot = fixture.Cache.Root }).UnpackAsync();
                // long enough ago that the next listing is no longer within the timestamp resolution of the change
                Directory.SetLastWriteTimeUtc(fixture.Cache.CbboDirectory, DateTime.UtcNow.AddHours(-2));
                ICbboRecord[] call = await client.GetCbbo1mAsync(Datasets.OpraPillar, new[] { Call }, DayStart, DayEnd, CacheMode.CacheOnly);
                await Assert.ThrowsExceptionAsync<NotCachedException>(() => client.GetCbbo1mAsync(Datasets.OpraPillar, new[] { Put }, DayStart, DayEnd, CacheMode.CacheOnly));

                Assert.IsTrue(File.Exists(fixture.DayFilePath(CacheFixture.Cbbo, Call, Day)));
                CollectionAssert.AreEqual(ReceivedTimes(Cbbo(Call, Day, 1)), ReceivedTimes(call));
                Assert.AreEqual(2, client.MonthFolderListingCount);
            }
        }

        [TestMethod]
        public async Task GetCbbo1mAsync_DayFileCompactedBetweenTwoReads_IsServedFromTheArchive()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                fixture.Cache.SaveDayFile(CacheFixture.Opra, CacheFixture.Cbbo, Call, Day, Cbbo(Call, Day, 1));
                await client.GetCbbo1mAsync(Datasets.OpraPillar, new[] { Call }, DayStart, DayEnd, CacheMode.CacheOnly);

                ArchiveCompactionReport report = await new DatabentoArchiveCompactor(fixture.Cache.CreateOptions(fixture.Clock)).CompactAsync();
                ICbboRecord[] served = await client.GetCbbo1mAsync(Datasets.OpraPillar, new[] { Call }, DayStart, DayEnd, CacheMode.CacheOnly);

                Assert.AreEqual(1, report.DayFilesDeleted);
                Assert.IsFalse(File.Exists(fixture.DayFilePath(CacheFixture.Cbbo, Call, Day)));
                CollectionAssert.AreEqual(ReceivedTimes(Cbbo(Call, Day, 1)), ReceivedTimes(served));
                Assert.AreEqual(0, fixture.Databento.TimeseriesRequests.Count);
            }
        }

        [TestMethod]
        public async Task EnsureCachedAsync_DaysInDayFiles_FindsThemWithoutListingTheMonthFolder()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                fixture.Cache.SaveDayFile(CacheFixture.Opra, CacheFixture.Cbbo, Call, Day, Cbbo(Call, Day, 1));
                fixture.Cache.SaveDayFile(CacheFixture.Opra, CacheFixture.Cbbo, Put, Day, Cbbo(Put, Day, 2));

                EnsureCachedReport report = await client.EnsureCachedAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call, Put }, DayStart, DayEnd);

                Assert.AreEqual(2, report.AlreadyCached);
                Assert.AreEqual(0, fixture.Databento.TimeseriesRequests.Count);
                Assert.AreEqual(0, client.MonthFolderListingCount);
            }
        }

        [TestMethod]
        public async Task GetCbbo1mAsync_DayNeitherInADayFileNorTheArchive_IsNotCached()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                fixture.Cache.WriteCbboFile(NovemberBuild, 0, new ArchiveSymbolDay<ICbboRecord>(Call, Day, new ICbboRecord[] { Cbbo(Call, Day, 1) }));
                Directory.SetLastWriteTimeUtc(fixture.Cache.CbboDirectory, DateTime.UtcNow.AddHours(-1));

                await Assert.ThrowsExceptionAsync<NotCachedException>(() => client.GetCbbo1mAsync(Datasets.OpraPillar, new[] { Put }, DayStart, DayEnd, CacheMode.CacheOnly));
                Assert.AreEqual(1, client.MonthFolderListingCount);
            }
        }
    }
}
