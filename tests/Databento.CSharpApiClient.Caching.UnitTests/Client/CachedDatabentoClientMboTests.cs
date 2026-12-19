// Ignore Spelling: Mbo dbnday

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.Caching.UnitTests.Archive;
using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;
using Databento.CSharpApiClient.Exceptions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static Databento.CSharpApiClient.Caching.UnitTests.Client.CachedClientFixture;

namespace Databento.CSharpApiClient.Caching.UnitTests.Client
{
    /// <summary>
    /// <see cref="CachedDatabentoClient.StreamMboAsync(string, IReadOnlyList{string}, DateTimeOffset, DateTimeOffset, CacheMode, CancellationToken)"/>: a cached day is read a slice at a time,
    /// from its <c>.dbnday</c> file or the month's archive; a final day not cached is downloaded, one symbol-day per request, straight into a <c>.dbnday</c> file and then served from it;
    /// a day not final is streamed as downloaded and not saved. Several symbols are merged by <c>ts_recv</c>. <c>GetMboAsync</c> returns the same stream as an array, and
    /// <c>EnsureCachedAsync</c> saves mbo through the same download; batch calls refuse mbo.
    /// </summary>
    [TestClass]
    public sealed class CachedDatabentoClientMboTests
    {
        private const string Future = "ESZ6";

        private const string Other = "NQZ6";

        private CachedClientFixture fixture;

        [TestInitialize]
        public void TestInitialize()
        {
            this.fixture = new CachedClientFixture();
            this.fixture.Databento.List(Future, Other);
        }

        [TestCleanup]
        public void TestCleanup()
        {
            this.fixture.Dispose();
        }

        [TestMethod]
        public async Task StreamMboAsync_DayNotCached_IsDownloadedIntoADbnDayFile_AndServedFromIt()
        {
            this.fixture.Databento.Add(Schema.Mbo, MboAt(Future, Day, 0.1, 13.5, 23.9));
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                List<IMboRecord> served = await StreamAsync(client, new[] { Future }, DayStart, DayEnd);

                CollectionAssert.AreEqual(Hours(Day, 0.1, 13.5, 23.9), ReceivedTimes(served));
                Assert.IsTrue(served.All(record => record.Symbol == Future));
                Assert.IsTrue(File.Exists(this.DayFilePath(Future, Day)), "saved as a .dbnday");
                CollectionAssert.AreEqual(Hours(Day, 0.1, 13.5, 23.9), ReceivedTimes(await ReadDayFileAsync(this.DayFilePath(Future, Day))));
                Assert.AreEqual(1, this.fixture.Databento.TimeseriesRequests.Count);

                List<IMboRecord> again = await StreamAsync(client, new[] { Future }, DayStart, DayEnd);

                Assert.AreEqual(3, again.Count);
                Assert.AreEqual(1, this.fixture.Databento.TimeseriesRequests.Count, "served from the cache the second time");
            }
        }

        [TestMethod]
        public async Task StreamMboAsync_DayCached_ServesOnlyTheRange_AndAsksNothing()
        {
            // 13.26 and 14.95 share the range's first and last slices, so only the trim within a slice keeps them out
            await this.SaveDayFileAsync(Future, Day, MboAt(Future, Day, 13.0, 13.26, 13.4, 14.2, 14.95, 15.1));
            this.RefuseEveryRequest();
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                List<IMboRecord> served = await StreamAsync(client, new[] { Future }, DayStart.AddHours(13.3), DayStart.AddHours(14.9), CacheMode.CacheOnly);

                CollectionAssert.AreEqual(Hours(Day, 13.4, 14.2), ReceivedTimes(served));
            }
        }

        [TestMethod]
        [DataRow(ArchiveFormat.DbnPack)]
        [DataRow(ArchiveFormat.Parquet)]
        public async Task StreamMboAsync_DayInTheMonthArchive_IsServed(ArchiveFormat format)
        {
            await this.SaveDayFileAsync(Future, Day, MboAt(Future, Day, 0.1, 13.5, 23.9));
            ArchiveCompactorOptions options = this.fixture.Cache.CreateOptions(new FakeTimeProvider(new DateTime(2026, 11, 19, 2, 0, 0, DateTimeKind.Utc)));
            options.ArchiveFormat = format;
            ArchiveCompactionReport report = await new DatabentoArchiveCompactor(options).CompactAsync();
            Assert.AreEqual(1L, report.DayFilesAbsorbed);
            this.RefuseEveryRequest();
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                List<IMboRecord> served = await StreamAsync(client, new[] { Future }, DayStart, DayEnd, CacheMode.CacheOnly);

                CollectionAssert.AreEqual(Hours(Day, 0.1, 13.5, 23.9), ReceivedTimes(served));
            }
        }

        [TestMethod]
        public async Task StreamMboAsync_TwoSymbols_AreMergedByReceivedTime_ATieInTheOrderGiven()
        {
            await this.SaveDayFileAsync(Future, Day, MboAt(Future, Day, 1, 3));
            await this.SaveDayFileAsync(Other, Day, MboAt(Other, Day, 2, 3));
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                List<IMboRecord> served = await StreamAsync(client, new[] { Other, Future }, DayStart, DayEnd, CacheMode.CacheOnly);

                CollectionAssert.AreEqual(new[] { Future, Other, Other, Future }, served.Select(record => record.Symbol).ToArray());
                CollectionAssert.AreEqual(Hours(Day, 1, 2, 3, 3), ReceivedTimes(served));
            }
        }

        [TestMethod]
        public async Task StreamMboAsync_TwoSymbolsOverTwoDays_SendsARequestPerSymbolDay()
        {
            this.fixture.Databento.Add(Schema.Mbo, MboAt(Future, Day, 1).Concat(MboAt(Future, Day.AddDays(1), 1)).Concat(MboAt(Other, Day, 2)).Concat(MboAt(Other, Day.AddDays(1), 2)).ToArray());
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                List<IMboRecord> served = await StreamAsync(client, new[] { Future, Other }, DayStart, DayStart.AddDays(2));

                Assert.AreEqual(4, served.Count);
                IReadOnlyList<FakeRequest> requests = this.fixture.Databento.TimeseriesRequests;
                Assert.AreEqual(4, requests.Count);
                Assert.IsTrue(requests.All(request => request.Symbols.Length == 1 && request.EndUtc - request.StartUtc == TimeSpan.FromDays(1)), "one symbol-day each");
                Assert.IsTrue(File.Exists(this.DayFilePath(Other, Day.AddDays(1))));
            }
        }

        [TestMethod]
        public async Task StreamMboAsync_DayNotSettled_IsStreamedAsDownloaded_AndNotSaved()
        {
            this.fixture.Clock.SetUtcNow(Day.AddDays(1).AddMinutes(10));
            this.fixture.Databento.AvailableEndUtc = Day.AddDays(1);
            this.fixture.Databento.Add(Schema.Mbo, MboAt(Future, Day, 0.1, 13.5, 23.9));
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                List<IMboRecord> served = await StreamAsync(client, new[] { Future }, DayStart, DayEnd);

                CollectionAssert.AreEqual(Hours(Day, 0.1, 13.5, 23.9), ReceivedTimes(served));
                Assert.IsFalse(File.Exists(this.DayFilePath(Future, Day)));

                await StreamAsync(client, new[] { Future }, DayStart, DayEnd);

                Assert.AreEqual(2, this.fixture.Databento.TimeseriesRequests.Count, "asked again, as nothing was saved");
            }
        }

        [TestMethod]
        public async Task StreamMboAsync_CacheOnlyWithDaysMissing_ThrowsNamingEachOne_BeforeServingAny()
        {
            await this.SaveDayFileAsync(Future, Day, MboAt(Future, Day, 1));
            this.RefuseEveryRequest();
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                List<IMboRecord> served = new();
                NotCachedException ex = await Assert.ThrowsExceptionAsync<NotCachedException>(async () =>
                {
                    await foreach(IMboRecord record in client.StreamMboAsync(Datasets.GlbxMdp3, new[] { Future, Other }, DayStart, DayStart.AddDays(2), CacheMode.CacheOnly))
                    {
                        served.Add(record);
                    }
                });

                Assert.AreEqual(0, served.Count);
                Assert.AreEqual(Schema.Mbo, ex.Schema);
                Assert.AreEqual(3, ex.MissingDayCount);
                CollectionAssert.AreEqual(new[] { Day.AddDays(1) }, ex.MissingDays[Future].ToArray());
                CollectionAssert.AreEqual(new[] { Day, Day.AddDays(1) }, ex.MissingDays[Other].ToArray());
            }
        }

        [TestMethod]
        public async Task StreamMboAsync_CacheOnlyWithADayFileNotReadable_ThrowsNamingIt_BeforeServingAny()
        {
            // the second day's file, not opened until the first day is served, is the one that can't be read
            DateTime next = Day.AddDays(1);
            await this.SaveDayFileAsync(Future, Day, MboAt(Future, Day, 1));
            await this.SaveDayFileAsync(Future, next, MboAt(Future, next, 1));
            await this.SaveDayFileAsync(Other, Day, MboAt(Other, Day, 1));
            this.SaveDamagedDayFile(Other, next);
            this.RefuseEveryRequest();
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                List<IMboRecord> served = new();
                NotCachedException ex = await Assert.ThrowsExceptionAsync<NotCachedException>(async () =>
                {
                    await foreach(IMboRecord record in client.StreamMboAsync(Datasets.GlbxMdp3, new[] { Future, Other }, DayStart, DayStart.AddDays(2), CacheMode.CacheOnly))
                    {
                        served.Add(record);
                    }
                });

                Assert.AreEqual(0, served.Count);
                Assert.AreEqual(1, ex.MissingDayCount);
                CollectionAssert.AreEqual(new[] { next }, ex.MissingDays[Other].ToArray());
            }
        }

        [TestMethod]
        public async Task StreamMboAsync_BypassOfADayFileNotReadable_SavesTheDownloadOverIt_WithoutReadingTheCondition()
        {
            this.SaveDamagedDayFile(Future, Day);
            this.fixture.Databento.Conditions[Day] = "degraded";
            this.fixture.Databento.Add(Schema.Mbo, MboAt(Future, Day, 2, 3));
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                List<IMboRecord> served = await StreamAsync(client, new[] { Future }, DayStart, DayEnd, CacheMode.Bypass);

                CollectionAssert.AreEqual(Hours(Day, 2, 3), ReceivedTimes(served));
                CollectionAssert.AreEqual(Hours(Day, 2, 3), ReceivedTimes(await ReadDayFileAsync(this.DayFilePath(Future, Day))));
                Assert.AreEqual(0, this.fixture.Databento.RequestsTo("metadata.get_dataset_condition").Count);
            }
        }

        [TestMethod]
        public async Task StreamMboAsync_StreamLeftEarly_ReleasesTheDayFile()
        {
            await this.SaveDayFileAsync(Future, Day, MboAt(Future, Day, 1, 2, 3));
            this.RefuseEveryRequest();
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                await foreach(IMboRecord record in client.StreamMboAsync(Datasets.GlbxMdp3, Future, DayStart, DayEnd, CacheMode.CacheOnly))
                {
                    break;
                }

                // a reader left open would refuse a handle that shares nothing
                using(FileStream exclusive = new(this.DayFilePath(Future, Day), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    Assert.IsTrue(exclusive.Length > 0);
                }
            }
        }

        [TestMethod]
        public async Task StreamMboAsync_BypassOfAnAvailableDay_ReplacesTheCachedDay()
        {
            await this.SaveDayFileAsync(Future, Day, MboAt(Future, Day, 1));
            this.fixture.Databento.Add(Schema.Mbo, MboAt(Future, Day, 2, 3));
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                List<IMboRecord> served = await StreamAsync(client, new[] { Future }, DayStart, DayEnd, CacheMode.Bypass);

                CollectionAssert.AreEqual(Hours(Day, 2, 3), ReceivedTimes(served));
                CollectionAssert.AreEqual(Hours(Day, 2, 3), ReceivedTimes(await ReadDayFileAsync(this.DayFilePath(Future, Day))));
                Assert.AreEqual(1, this.fixture.Databento.RequestsTo("metadata.get_dataset_condition").Count, "the day's condition read before the download");
            }
        }

        [TestMethod]
        public async Task StreamMboAsync_BypassOfADegradedDay_ServesTheDownload_AndKeepsTheCachedDay()
        {
            await this.SaveDayFileAsync(Future, Day, MboAt(Future, Day, 1));
            this.fixture.Databento.Conditions[Day] = "degraded";
            this.fixture.Databento.Add(Schema.Mbo, MboAt(Future, Day, 2, 3));
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                List<IMboRecord> served = await StreamAsync(client, new[] { Future }, DayStart, DayEnd, CacheMode.Bypass);

                CollectionAssert.AreEqual(Hours(Day, 2, 3), ReceivedTimes(served));
                CollectionAssert.AreEqual(Hours(Day, 1), ReceivedTimes(await ReadDayFileAsync(this.DayFilePath(Future, Day))));
            }
        }

        [TestMethod]
        public async Task StreamMboAsync_EmptyDayOfAListedSymbol_IsServedEmpty_AndNotSaved()
        {
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                List<IMboRecord> served = await StreamAsync(client, new[] { Future }, DayStart, DayEnd);

                Assert.AreEqual(0, served.Count);
                Assert.IsFalse(File.Exists(this.DayFilePath(Future, Day)), "the symbology lookup finds it listed");
            }
        }

        [TestMethod]
        public async Task StreamMboAsync_EmptyDayWithCacheAlways_IsSavedEmpty()
        {
            using(CachedDatabentoClient client = this.fixture.CreateClient(options => options.EmptyDayPolicy = EmptyDayPolicy.CacheAlways))
            {
                List<IMboRecord> served = await StreamAsync(client, new[] { Future }, DayStart, DayEnd);

                Assert.AreEqual(0, served.Count);
                Assert.AreEqual(0, (await ReadDayFileAsync(this.DayFilePath(Future, Day))).Length);

                await StreamAsync(client, new[] { Future }, DayStart, DayEnd);

                Assert.AreEqual(1, this.fixture.Databento.TimeseriesRequests.Count);
            }
        }

        [TestMethod]
        public async Task StreamMboAsync_SymbolNotListed_IsServedEmpty_AndSavedEmpty()
        {
            const string Unlisted = "ESZ9";
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                List<IMboRecord> served = await StreamAsync(client, new[] { Unlisted }, DayStart, DayEnd);

                Assert.AreEqual(0, served.Count);
                Assert.AreEqual(0, (await ReadDayFileAsync(this.DayFilePath(Unlisted, Day))).Length, "saved empty, as it was not listed");
            }
        }

        [TestMethod]
        public async Task StreamMboAsync_SymbolRefusedButListed_Throws()
        {
            this.fixture.Databento.Respond = request => request.EndpointPath == "timeseries.get_range"
                ? FakeDatabento.Error(System.Net.HttpStatusCode.BadRequest, "symbology_invalid_request")
                : null;
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                await Assert.ThrowsExceptionAsync<DatabentoHttpException>(() => StreamAsync(client, new[] { Future }, DayStart, DayEnd));

                Assert.IsFalse(File.Exists(this.DayFilePath(Future, Day)));
            }
        }

        [TestMethod]
        public async Task StreamMboAsync_DayPastTheAvailableEnd_IsCutThere_ServedAsDownloaded_AndNotSaved()
        {
            this.fixture.Databento.AvailableEndUtc = Day.AddHours(14);
            this.fixture.Databento.Add(Schema.Mbo, MboAt(Future, Day, 0.1, 13.5, 23.9));
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                List<IMboRecord> served = await StreamAsync(client, new[] { Future }, DayStart, DayEnd);

                CollectionAssert.AreEqual(Hours(Day, 0.1, 13.5), ReceivedTimes(served));
                Assert.IsFalse(File.Exists(this.DayFilePath(Future, Day)));
                Assert.AreEqual(Day.AddHours(14), this.fixture.Databento.TimeseriesRequests.Last().EndUtc.UtcDateTime, "sent once more, cut at the available end");
            }
        }

        [TestMethod]
        public async Task StreamMboAsync_DayPastTheAvailableEndWithThrow_ServesTheCutDay_ThenThrows()
        {
            this.fixture.Databento.AvailableEndUtc = Day.AddHours(14);
            this.fixture.Databento.Add(Schema.Mbo, MboAt(Future, Day, 0.1, 13.5, 23.9));
            using(CachedDatabentoClient client = this.fixture.CreateClient(options => options.AvailableEndRefusal = AvailableEndRefusal.Throw))
            {
                List<IMboRecord> served = new();
                await Assert.ThrowsExceptionAsync<DatabentoHttpException>(async () =>
                {
                    await foreach(IMboRecord record in client.StreamMboAsync(Datasets.GlbxMdp3, Future, DayStart, DayEnd))
                    {
                        served.Add(record);
                    }
                });

                CollectionAssert.AreEqual(Hours(Day, 0.1, 13.5), ReceivedTimes(served));
            }
        }

        [TestMethod]
        public async Task StreamMboAsync_TwoCallsForTheSameDayAtOnce_DownloadItOnce()
        {
            this.fixture.Databento.Add(Schema.Mbo, MboAt(Future, Day, 0.1, 13.5));
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
            this.fixture.Databento.BeforeTimeseries = () =>
            {
                asked.TrySetResult();
                return release.Task;
            };
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                Task<List<IMboRecord>> first = Task.Run(() => StreamAsync(client, new[] { Future }, DayStart, DayEnd));
                await asked.Task;
                Task<List<IMboRecord>> second = Task.Run(() => StreamAsync(client, new[] { Future }, DayStart, DayEnd));
                await Task.Delay(50);
                release.SetResult();

                Assert.AreEqual(2, (await first).Count);
                Assert.AreEqual(2, (await second).Count);
                Assert.AreEqual(1, this.fixture.Databento.TimeseriesRequests.Count);
            }
        }

        [TestMethod]
        public async Task GetMboAsync_DaysNotCached_AreDownloadedASymbolDayPerRequest_IntoDbnDayFiles_AndReturnedMerged()
        {
            this.fixture.Databento.Add(Schema.Mbo, MboAt(Future, Day, 1, 3));
            this.fixture.Databento.Add(Schema.Mbo, MboAt(Other, Day, 2));
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                IMboRecord[] served = await client.GetMboAsync(Datasets.GlbxMdp3, new[] { Future, Other }, DayStart, DayEnd);

                CollectionAssert.AreEqual(Hours(Day, 1, 2, 3), ReceivedTimes(served));
                CollectionAssert.AreEqual(new[] { Future, Other, Future }, served.Select(record => record.Symbol).ToArray());
                IReadOnlyList<FakeRequest> requests = this.fixture.Databento.TimeseriesRequests;
                Assert.AreEqual(2, requests.Count);
                Assert.IsTrue(requests.All(request => request.Symbols.Length == 1), "a symbol-day per request");
                Assert.IsTrue(File.Exists(this.DayFilePath(Future, Day)));
                Assert.IsTrue(File.Exists(this.DayFilePath(Other, Day)));

                IMboRecord[] again = await client.GetMboAsync(Datasets.GlbxMdp3, new[] { Future, Other }, DayStart, DayEnd, CacheMode.CacheOnly);

                Assert.AreEqual(3, again.Length);
                Assert.AreEqual(2, this.fixture.Databento.TimeseriesRequests.Count);
            }
        }

        [TestMethod]
        public async Task GetMboAsync_DayCached_ReturnsOnlyTheRange_AndAsksNothing()
        {
            await this.SaveDayFileAsync(Future, Day, MboAt(Future, Day, 13.0, 13.26, 13.4, 14.2, 14.95, 15.1));
            this.RefuseEveryRequest();
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                IMboRecord[] served = await client.GetMboAsync(Datasets.GlbxMdp3, Future, DayStart.AddHours(13.3), DayStart.AddHours(14.9));

                CollectionAssert.AreEqual(Hours(Day, 13.4, 14.2), ReceivedTimes(served));
            }
        }

        [TestMethod]
        [DataRow(ArchiveFormat.DbnPack)]
        [DataRow(ArchiveFormat.Parquet)]
        public async Task GetMboAsync_DayInTheMonthArchive_IsReturned(ArchiveFormat format)
        {
            await this.SaveDayFileAsync(Future, Day, MboAt(Future, Day, 0.1, 13.5, 23.9));
            ArchiveCompactorOptions options = this.fixture.Cache.CreateOptions(new FakeTimeProvider(new DateTime(2026, 11, 19, 2, 0, 0, DateTimeKind.Utc)));
            options.ArchiveFormat = format;
            Assert.AreEqual(1L, (await new DatabentoArchiveCompactor(options).CompactAsync()).DayFilesAbsorbed);
            this.RefuseEveryRequest();
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                IMboRecord[] served = await client.GetMboAsync(Datasets.GlbxMdp3, Future, DayStart, DayEnd, CacheMode.CacheOnly);

                CollectionAssert.AreEqual(Hours(Day, 0.1, 13.5, 23.9), ReceivedTimes(served));
            }
        }

        [TestMethod]
        public async Task GetMboAsync_CacheOnlyWithADayMissing_ThrowsNamingIt()
        {
            await this.SaveDayFileAsync(Future, Day, MboAt(Future, Day, 1));
            this.RefuseEveryRequest();
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                NotCachedException ex = await Assert.ThrowsExceptionAsync<NotCachedException>(
                    () => client.GetMboAsync(Datasets.GlbxMdp3, new[] { Future, Other }, DayStart, DayEnd, CacheMode.CacheOnly));

                Assert.AreEqual(1, ex.MissingDayCount);
                CollectionAssert.AreEqual(new[] { Day }, ex.MissingDays[Other].ToArray());
            }
        }

        [TestMethod]
        public async Task GetMboAsync_SymbolRefusedButListed_Throws_AndSavesNothing()
        {
            this.fixture.Databento.Respond = request => request.EndpointPath == "timeseries.get_range"
                ? FakeDatabento.Error(System.Net.HttpStatusCode.BadRequest, "symbology_invalid_request")
                : null;
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                await Assert.ThrowsExceptionAsync<DatabentoHttpException>(() => client.GetMboAsync(Datasets.GlbxMdp3, Future, DayStart, DayEnd));

                Assert.IsFalse(File.Exists(this.DayFilePath(Future, Day)));
            }
        }

        [TestMethod]
        public async Task GetMboAsync_AsTheClientsOwnInterface_AndAsTheSyncExtension_IsServedFromTheCache()
        {
            await this.SaveDayFileAsync(Future, Day, MboAt(Future, Day, 1, 2));
            this.RefuseEveryRequest();
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                IDatabentoTimeseriesClient timeseries = client;
                ICachedDatabentoClient cached = client;

                CollectionAssert.AreEqual(Hours(Day, 1, 2), ReceivedTimes(await timeseries.GetMboAsync(Datasets.GlbxMdp3, new[] { Future }, DayStart, DayEnd)));
                CollectionAssert.AreEqual(Hours(Day, 1, 2), ReceivedTimes(cached.GetMbo(Datasets.GlbxMdp3, Future, DayStart, DayEnd, CacheMode.CacheOnly)));
            }
        }

        [TestMethod]
        public async Task EnsureCachedAsync_Mbo_SavesEachMissingSymbolDay_ASymbolDayPerRequest()
        {
            DateTime next = Day.AddDays(1);
            await this.SaveDayFileAsync(Future, Day, MboAt(Future, Day, 1));
            this.fixture.Databento.Add(Schema.Mbo, MboAt(Future, next, 1));
            this.fixture.Databento.Add(Schema.Mbo, MboAt(Other, Day, 1));
            this.fixture.Databento.Add(Schema.Mbo, MboAt(Other, next, 1));
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                EnsureCachedReport report = await client.EnsureCachedAsync(Datasets.GlbxMdp3, Schema.Mbo, new[] { Future, Other }, DayStart, DayStart.AddDays(2));

                Assert.AreEqual(1, report.AlreadyCached);
                Assert.AreEqual(3, report.Saved);
                Assert.AreEqual(0, report.NotCachedSymbolDays.Count);
                IReadOnlyList<FakeRequest> requests = this.fixture.Databento.TimeseriesRequests;
                Assert.AreEqual(3, requests.Count);
                Assert.IsTrue(requests.All(request => request.Symbols.Length == 1 && request.EndUtc - request.StartUtc <= TimeSpan.FromDays(1)), "a symbol-day per request");
                CollectionAssert.AreEqual(Hours(next, 1), ReceivedTimes(await ReadDayFileAsync(this.DayFilePath(Other, next))));
            }
        }

        [TestMethod]
        public async Task EnsureCachedAsync_MboPastTheAvailableEnd_SavesTheDayBefore_AndCountsTheCutDay()
        {
            DateTime next = Day.AddDays(1);
            this.fixture.Databento.AvailableEndUtc = next.AddHours(14);
            this.fixture.Databento.Add(Schema.Mbo, MboAt(Future, Day, 1));
            this.fixture.Databento.Add(Schema.Mbo, MboAt(Future, next, 1));
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                EnsureCachedReport report = await client.EnsureCachedAsync(Datasets.GlbxMdp3, Schema.Mbo, new[] { Future }, DayStart, DayStart.AddDays(2));

                Assert.AreEqual(1, report.Saved);
                Assert.AreEqual(1, report.PastAvailableEnd);
                Assert.AreEqual(0, report.NotSettled);
                CollectionAssert.AreEqual(new[] { new KeyValuePair<string, DateTime>(Future, next) }, report.NotCachedSymbolDays.ToArray());
                Assert.IsFalse(File.Exists(this.DayFilePath(Future, next)));
            }
        }

        [TestMethod]
        public async Task EnsureCachedAsync_MboPastTheAvailableEndWithThrow_SavesTheDayBefore_ThenThrows()
        {
            DateTime next = Day.AddDays(1);
            this.fixture.Databento.AvailableEndUtc = next.AddHours(14);
            this.fixture.Databento.Add(Schema.Mbo, MboAt(Future, Day, 1));
            this.fixture.Databento.Add(Schema.Mbo, MboAt(Future, next, 1));
            using(CachedDatabentoClient client = this.fixture.CreateClient(options => options.AvailableEndRefusal = AvailableEndRefusal.Throw))
            {
                await Assert.ThrowsExceptionAsync<DatabentoHttpException>(
                    () => client.EnsureCachedAsync(Datasets.GlbxMdp3, Schema.Mbo, new[] { Future }, DayStart, DayStart.AddDays(2)));

                Assert.IsTrue(File.Exists(this.DayFilePath(Future, Day)));
                Assert.IsFalse(File.Exists(this.DayFilePath(Future, next)));
            }
        }

        [TestMethod]
        public async Task EnsureCachedAsync_MboDayNotSettled_IsNotSaved_AndCountedNotSettled()
        {
            this.fixture.Clock.SetUtcNow(Day.AddDays(1).AddMinutes(10));
            this.fixture.Databento.AvailableEndUtc = Day.AddDays(1);
            this.fixture.Databento.Add(Schema.Mbo, MboAt(Future, Day, 1));
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                EnsureCachedReport report = await client.EnsureCachedAsync(Datasets.GlbxMdp3, Schema.Mbo, new[] { Future }, DayStart, DayEnd);

                Assert.AreEqual(0, report.Saved);
                Assert.AreEqual(1, report.NotSettled);
                Assert.IsFalse(File.Exists(this.DayFilePath(Future, Day)));
            }
        }

        [TestMethod]
        public async Task EnsureCachedAsync_MboDayAStreamIsDownloading_IsWaitedFor_AndNotAskedAgain()
        {
            this.fixture.Databento.Add(Schema.Mbo, MboAt(Future, Day, 0.1, 13.5));
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
            this.fixture.Databento.BeforeTimeseries = () =>
            {
                asked.TrySetResult();
                return release.Task;
            };
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                Task<List<IMboRecord>> stream = Task.Run(() => StreamAsync(client, new[] { Future }, DayStart, DayEnd));
                await asked.Task;
                Task<EnsureCachedReport> ensure = Task.Run(() => client.EnsureCachedAsync(Datasets.GlbxMdp3, Schema.Mbo, new[] { Future }, DayStart, DayEnd));
                await Task.Delay(50);
                release.SetResult();

                Assert.AreEqual(2, (await stream).Count);
                Assert.AreEqual(1, (await ensure).Saved);
                Assert.AreEqual(1, this.fixture.Databento.TimeseriesRequests.Count);
            }
        }

        [TestMethod]
        public async Task EnsureCachedAsyncAndStreamMboAsync_WithCheckAvailabilityFirst_ReadTheDatasetRangeOnceACall()
        {
            DateTime next = Day.AddDays(1);
            foreach(string symbol in new[] { Future, Other })
            {
                this.fixture.Databento.Add(Schema.Mbo, MboAt(symbol, Day, 1));
                this.fixture.Databento.Add(Schema.Mbo, MboAt(symbol, next, 1));
            }

            using(CachedDatabentoClient client = this.fixture.CreateClient(options => options.CheckAvailabilityFirst = true))
            {
                EnsureCachedReport report = await client.EnsureCachedAsync(Datasets.GlbxMdp3, Schema.Mbo, new[] { Future }, DayStart, DayStart.AddDays(2));

                Assert.AreEqual(2, report.Saved);
                Assert.AreEqual(1, this.fixture.Databento.RequestsTo("metadata.get_dataset_range").Count, "one read for both symbol-days");

                List<IMboRecord> served = await StreamAsync(client, new[] { Future, Other }, DayStart, DayStart.AddDays(2));

                Assert.AreEqual(4, served.Count);
                Assert.AreEqual(2, this.fixture.Databento.RequestsTo("metadata.get_dataset_range").Count, "one more read for the stream's two downloads");
            }
        }

        [TestMethod]
        public async Task BatchJob_Mbo_IsRefusedAsNotSupported_AndAsksNothing()
        {
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                await Assert.ThrowsExceptionAsync<NotSupportedException>(() => client.RunBatchJobAsync(Datasets.GlbxMdp3, Schema.Mbo, new[] { Future }, DayStart, DayEnd, 1m));

                Assert.AreEqual(0, this.fixture.Databento.RequestsTo("batch.submit_job").Count + this.fixture.Databento.RequestsTo("metadata.get_cost").Count);
            }
        }

        [TestMethod]
        public async Task StreamMbo_ThroughTheInterfacesSyncExtension_ServesTheSame()
        {
            await this.SaveDayFileAsync(Future, Day, MboAt(Future, Day, 1, 2));
            this.RefuseEveryRequest();
            using(CachedDatabentoClient client = this.fixture.CreateClient())
            {
                ICachedDatabentoClient cached = client;

                IMboRecord[] served = cached.StreamMbo(Datasets.GlbxMdp3, Future, DayStart, DayEnd, CacheMode.CacheOnly).ToArray();

                CollectionAssert.AreEqual(Hours(Day, 1, 2), ReceivedTimes(served));
            }
        }

        private static async Task<List<IMboRecord>> StreamAsync(CachedDatabentoClient client, string[] symbols, DateTimeOffset startUtc, DateTimeOffset endUtc, CacheMode cacheMode = CacheMode.Use)
        {
            List<IMboRecord> served = new();
            await foreach(IMboRecord record in client.StreamMboAsync(Datasets.GlbxMdp3, symbols, startUtc, endUtc, cacheMode))
            {
                served.Add(record);
            }

            return served;
        }

        /// <summary>
        /// Creates MBO records of a symbol received at hours of a day, each with its own values
        /// </summary>
        private static MboRecordDbn[] MboAt(string symbol, DateTime day, params double[] hours)
        {
            MboRecordDbn[] records = Enumerable.Range(1, hours.Length).Select(ArchiveTestRecords.CreateFullyPopulated<MboRecordDbn>).ToArray();
            for(int i = 0; i < records.Length; ++i)
            {
                records[i].Symbol = symbol;
                records[i].TsReceivedUtc = DateTime.SpecifyKind(day, DateTimeKind.Utc).AddHours(hours[i]);
            }

            return records;
        }

        private static DateTime[] Hours(DateTime day, params double[] hours)
        {
            return hours.Select(hour => DateTime.SpecifyKind(day, DateTimeKind.Utc).AddHours(hour)).ToArray();
        }

        private static DateTime[] ReceivedTimes(IEnumerable<IMboRecord> records)
        {
            return records.Select(record => record.TsReceivedUtc.Value).ToArray();
        }

        private static Task<MboRecordDbn[]> ReadDayFileAsync(string path)
        {
            return DayFile.ReadAsync(path, DayFileFormats.Mbo, CancellationToken.None);
        }

        private string DayFilePath(string symbol, DateTime day)
        {
            return DayFileName.GetPath(this.fixture.Cache.MonthDirectory(Datasets.GlbxMdp3, Schema.Mbo, day.Year, day.Month), symbol, day, CacheMetadata.UtcCutoff, DbnDayFile.Extension);
        }

        private async Task SaveDayFileAsync(string symbol, DateTime day, MboRecordDbn[] records)
        {
            CacheMetadata.EnsureCreated(this.fixture.Cache.Root);
            Assert.IsTrue(await DayFile.WriteAsync(this.DayFilePath(symbol, day), DayFileFormats.Mbo, Datasets.GlbxMdp3, symbol, day, records, overwrite: false, CancellationToken.None));
        }

        private void SaveDamagedDayFile(string symbol, DateTime day)
        {
            CacheMetadata.EnsureCreated(this.fixture.Cache.Root);
            string path = this.DayFilePath(symbol, day);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
        }

        private void RefuseEveryRequest()
        {
            this.fixture.Databento.Respond = request => throw new HttpRequestException("A cache-only call asked Databento: " + request.EndpointPath);
        }
    }
}
