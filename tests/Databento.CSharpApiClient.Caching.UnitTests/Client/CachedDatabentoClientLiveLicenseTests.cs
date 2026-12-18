// Ignore Spelling: Cbbo

using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;
using Databento.CSharpApiClient.Exceptions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static Databento.CSharpApiClient.Caching.UnitTests.Client.CachedClientFixture;

namespace Databento.CSharpApiClient.Caching.UnitTests.Client
{
    /// <summary>
    /// A range reaching into today under a live license, where Databento serves today about 15 minutes behind real time: the day is served as far as Databento has it, never saved until it
    /// has ended plus <see cref="CachedDatabentoClientOptions.SettleDelay"/>, asked for again by each later request, and saved whole by the first request after it settles
    /// </summary>
    [TestClass]
    public sealed class CachedDatabentoClientLiveLicenseTests
    {
        private const string RangePath = "metadata.get_dataset_range";

        /// <summary>
        /// How far a live license's data trails real time
        /// </summary>
        private static readonly TimeSpan DelayedBy = TimeSpan.FromMinutes(15);

        /// <summary>
        /// The day still trading, a Tuesday
        /// </summary>
        private static readonly DateTime Today = new(2026, 11, 3, 0, 0, 0, DateTimeKind.Utc);

        private static readonly DateTime Yesterday = Today.AddDays(-1);

        private static DateTimeOffset TodayStart => new(Today);

        private static DateTimeOffset TodayEnd => new(Today.AddDays(1));

        private static DateTimeOffset YesterdayStart => new(Yesterday);

        /// <summary>
        /// Moves the clock, and Databento's available end with it 15 minutes behind, as a live license sees it
        /// </summary>
        private static void SetNow(CachedClientFixture fixture, DateTime nowUtc)
        {
            fixture.Clock.SetUtcNow(nowUtc);
            fixture.Databento.AvailableEndUtc = nowUtc.Subtract(DelayedBy);
        }

        /// <summary>
        /// Creates a client over the fixture at 15:00 of today, with records of the call at 14:00 and 14:50 of today, the second still behind the delay
        /// </summary>
        private static CachedDatabentoClient CreateClient(CachedClientFixture fixture, Action<CachedDatabentoClientOptions> change = null)
        {
            SetNow(fixture, Today.AddHours(15));
            fixture.Databento.Add(Schema.ConsolidatedBBO1Min, CbboAt(Call, Today.AddHours(14)), CbboAt(Call, Today.AddHours(14).AddMinutes(50)));
            return fixture.CreateClient(change);
        }

        private static int CountRangeReads(CachedClientFixture fixture)
        {
            return fixture.Databento.RequestsTo(RangePath).Count;
        }

        /// <summary>
        /// Asserts the call's today has no day file; the archive is written only by compaction, from day files
        /// </summary>
        private static void AssertTodayNotSaved(CachedClientFixture fixture, string because)
        {
            Assert.IsNull(fixture.ReadCbboDayFile(Call, Today), because);
        }

        [TestMethod]
        public async Task GetCbbo1mAsync_Today_IsServedUpToTheAvailableEndAndNotSaved()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = CreateClient(fixture))
            {
                ICbboRecord[] served = await client.GetCbbo1mAsync(Datasets.OpraPillar, Call, TodayStart, TodayEnd);

                CollectionAssert.AreEqual(new[] { Today.AddHours(14) }, ReceivedTimes(served), "14:50 is past the end, 14:45");
                Assert.AreEqual(2, fixture.Databento.TimeseriesRequests.Count, "refused past the end, then cut at it");
                Assert.AreEqual(new DateTimeOffset(Today.AddHours(14).AddMinutes(45)), fixture.Databento.TimeseriesRequests[1].EndUtc);
                Assert.AreEqual(0, fixture.Cache.DayFiles(fixture.Cache.Root).Length, "no day file at all");
                AssertTodayNotSaved(fixture, "today is still trading");
            }
        }

        [TestMethod]
        public async Task GetCbbo1mAsync_RangeFromYesterdayIntoToday_SavesYesterdayAndNotToday()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = CreateClient(fixture))
            {
                fixture.Databento.Add(Schema.ConsolidatedBBO1Min, CbboAt(Call, Yesterday.AddHours(14)));

                ICbboRecord[] served = await client.GetCbbo1mAsync(Datasets.OpraPillar, Call, YesterdayStart, TodayEnd);

                CollectionAssert.AreEqual(new[] { Yesterday.AddHours(14), Today.AddHours(14) }, ReceivedTimes(served));
                Assert.AreEqual(1, fixture.ReadCbboDayFile(Call, Yesterday).Length, "yesterday has settled");
                AssertTodayNotSaved(fixture, "today is still trading");
            }
        }

        [TestMethod]
        public async Task GetCbbo1mAsync_ThrowRangeIntoToday_SavesYesterdayAndThrowsDatabentosRefusal()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = CreateClient(fixture, options => options.AvailableEndRefusal = AvailableEndRefusal.Throw))
            {
                fixture.Databento.Add(Schema.ConsolidatedBBO1Min, CbboAt(Call, Yesterday.AddHours(14)));

                DatabentoHttpException thrown = await Assert.ThrowsExceptionAsync<DatabentoHttpException>(() => client.GetCbbo1mAsync(Datasets.OpraPillar, Call, YesterdayStart, TodayEnd));

                Assert.AreEqual(DatabentoErrorCase.DataEndAfterAvailableEnd, thrown.Code);
                Assert.AreEqual(1, fixture.ReadCbboDayFile(Call, Yesterday).Length, "the days before the end are saved first");
                AssertTodayNotSaved(fixture, "today is still trading");
            }
        }

        [TestMethod]
        public async Task GetCbbo1mAsync_LaterTheSameDay_IsCutAtTheRememberedEndUntilTheGridLineThenAsksAgainForTheNewerRecords()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = CreateClient(fixture))
            {
                await client.GetCbbo1mAsync(Datasets.OpraPillar, Call, TodayStart, TodayEnd);

                // ten minutes on, Databento has 14:50, but the end read at 15:00 is used until 15:15
                SetNow(fixture, Today.AddHours(15).AddMinutes(10));
                ICbboRecord[] beforeTheLine = await client.GetCbbo1mAsync(Datasets.OpraPillar, Call, TodayStart, TodayEnd);
                int requestsBeforeTheLine = fixture.Databento.TimeseriesRequests.Count;

                SetNow(fixture, Today.AddHours(15).AddMinutes(15));
                ICbboRecord[] onTheLine = await client.GetCbbo1mAsync(Datasets.OpraPillar, Call, TodayStart, TodayEnd);

                CollectionAssert.AreEqual(new[] { Today.AddHours(14) }, ReceivedTimes(beforeTheLine));
                Assert.AreEqual(3, requestsBeforeTheLine, "the first call's two, then one cut at the remembered end");
                Assert.AreEqual(new DateTimeOffset(Today.AddHours(14).AddMinutes(45)), fixture.Databento.TimeseriesRequests[2].EndUtc);
                CollectionAssert.AreEqual(new[] { Today.AddHours(14), Today.AddHours(14).AddMinutes(50) }, ReceivedTimes(onTheLine), "asked again, the newer record comes");
                Assert.AreEqual(5, fixture.Databento.TimeseriesRequests.Count, "uncut and refused, then cut at the end read again");
                Assert.AreEqual(new DateTimeOffset(Today.AddHours(15)), fixture.Databento.TimeseriesRequests[4].EndUtc);
                Assert.AreEqual(2, CountRangeReads(fixture));
                AssertTodayNotSaved(fixture, "today is still trading");
            }
        }

        [TestMethod]
        public async Task GetCbbo1mAsync_CheckAvailabilityFirstLaterTheSameDay_AsksAgainAndGetsTheNewerRecords()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = CreateClient(fixture, options => options.CheckAvailabilityFirst = true))
            {
                ICbboRecord[] first = await client.GetCbbo1mAsync(Datasets.OpraPillar, Call, TodayStart, TodayEnd);
                SetNow(fixture, Today.AddHours(15).AddMinutes(10));

                ICbboRecord[] second = await client.GetCbbo1mAsync(Datasets.OpraPillar, Call, TodayStart, TodayEnd);

                CollectionAssert.AreEqual(new[] { Today.AddHours(14) }, ReceivedTimes(first));
                CollectionAssert.AreEqual(new[] { Today.AddHours(14), Today.AddHours(14).AddMinutes(50) }, ReceivedTimes(second));
                Assert.AreEqual(2, fixture.Databento.TimeseriesRequests.Count, "one each, cut before it is sent");
                Assert.AreEqual(new DateTimeOffset(Today.AddHours(14).AddMinutes(55)), fixture.Databento.TimeseriesRequests[1].EndUtc);
                AssertTodayNotSaved(fixture, "today is still trading");
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task GetCbbo1mAsync_TodayEndedPlusTheSettleDelay_IsSavedWholeByTheNextRequestAndServedFromTheCacheAfter(bool checkAvailabilityFirst)
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = CreateClient(fixture, options => options.CheckAvailabilityFirst = checkAvailabilityFirst))
            {
                fixture.Databento.Add(Schema.ConsolidatedBBO1Min, CbboAt(Call, Today.AddHours(23).AddMinutes(59)));
                await client.GetCbbo1mAsync(Datasets.OpraPillar, Call, TodayStart, TodayEnd);

                // ended 14 minutes ago: Databento has up to 23:59, so the request is cut short of the day's end
                SetNow(fixture, Today.AddDays(1).AddMinutes(14));
                ICbboRecord[] beforeTheFeedPassesMidnight = await client.GetCbbo1mAsync(Datasets.OpraPillar, Call, TodayStart, TodayEnd);
                CbboRecordDbn[] savedBeforeTheFeedPassesMidnight = fixture.ReadCbboDayFile(Call, Today);

                // 29 minutes: Databento has the whole day, but the 30-minute default leaves a buffer past its 15-minute delay
                SetNow(fixture, Today.AddDays(1).AddMinutes(29));
                ICbboRecord[] withinTheBuffer = await client.GetCbbo1mAsync(Datasets.OpraPillar, Call, TodayStart, TodayEnd);
                CbboRecordDbn[] savedWithinTheBuffer = fixture.ReadCbboDayFile(Call, Today);

                SetNow(fixture, Today.AddDays(1).AddMinutes(30));
                ICbboRecord[] settled = await client.GetCbbo1mAsync(Datasets.OpraPillar, Call, TodayStart, TodayEnd);
                int requestsOnceSettled = fixture.Databento.TimeseriesRequests.Count;
                SetNow(fixture, Today.AddDays(1).AddHours(2));
                ICbboRecord[] fromTheCache = await client.GetCbbo1mAsync(Datasets.OpraPillar, Call, TodayStart, TodayEnd);

                Assert.AreEqual(2, beforeTheFeedPassesMidnight.Length, "23:59 is still past the end");
                Assert.IsNull(savedBeforeTheFeedPassesMidnight, "not settled");
                Assert.AreEqual(3, withinTheBuffer.Length, "the whole day");
                Assert.IsNull(savedWithinTheBuffer, "ended 29 minutes ago, under the 30-minute default");
                Assert.AreEqual(3, settled.Length);
                Assert.AreEqual(3, fixture.ReadCbboDayFile(Call, Today).Length, "saved whole");
                Assert.AreEqual(requestsOnceSettled, fixture.Databento.TimeseriesRequests.Count, "served from the cache");
                CollectionAssert.AreEqual(ReceivedTimes(settled), ReceivedTimes(fromTheCache));
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task GetCbbo1mAsync_TodayEndedAndAvailableWithinTheSettleDelay_IsServedWholeAndNotSaved(bool checkAvailabilityFirst)
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = CreateClient(fixture, options => options.CheckAvailabilityFirst = checkAvailabilityFirst))
            {
                // 00:25, and the delayed data is past midnight: nothing cuts the request, so the settle delay alone keeps the day from being saved
                SetNow(fixture, Today.AddDays(1).AddMinutes(25));

                ICbboRecord[] served = await client.GetCbbo1mAsync(Datasets.OpraPillar, Call, TodayStart, TodayEnd);

                Assert.AreEqual(2, served.Length);
                Assert.AreEqual(TodayEnd, fixture.Databento.TimeseriesRequests[0].EndUtc, "uncut");
                AssertTodayNotSaved(fixture, "ended 25 minutes ago, under the 30-minute default");
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task GetCbbo1mAsync_TodaySettledWithDatabentoFurtherBehind_IsServedUpToTheEndAndNotSaved(bool checkAvailabilityFirst)
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = CreateClient(fixture, options => options.CheckAvailabilityFirst = checkAvailabilityFirst))
            {
                // 00:40, the day settled, but Databento's data lags 50 minutes and ends at 23:50: the cut alone keeps the day from being saved short
                fixture.Databento.Add(Schema.ConsolidatedBBO1Min, CbboAt(Call, Today.AddHours(23).AddMinutes(55)));
                fixture.Clock.SetUtcNow(Today.AddDays(1).AddMinutes(40));
                fixture.Databento.AvailableEndUtc = Today.AddDays(1).AddMinutes(-10);

                ICbboRecord[] served = await client.GetCbbo1mAsync(Datasets.OpraPillar, Call, TodayStart, TodayEnd);

                Assert.AreEqual(2, served.Length, "23:55 is past the end");
                AssertTodayNotSaved(fixture, "it ends past the available end");
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task GetCbbo1mAsync_EmptyToday_IsNotSavedWhileTradingAndSavedEmptyOnceSettled(bool checkAvailabilityFirst)
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = CreateClient(fixture, options =>
            {
                options.CheckAvailabilityFirst = checkAvailabilityFirst;
                options.EmptyDayPolicy = EmptyDayPolicy.CacheAlways;
            }))
            {
                ICbboRecord[] served = await client.GetCbbo1mAsync(Datasets.OpraPillar, Put, TodayStart, TodayEnd);
                SetNow(fixture, Today.AddHours(23).AddMinutes(59));
                ICbboRecord[] later = await client.GetCbbo1mAsync(Datasets.OpraPillar, Put, TodayStart, TodayEnd);
                CbboRecordDbn[] savedWhileTrading = fixture.ReadCbboDayFile(Put, Today);
                SetNow(fixture, Today.AddDays(1).AddMinutes(30));
                ICbboRecord[] settled = await client.GetCbbo1mAsync(Datasets.OpraPillar, Put, TodayStart, TodayEnd);

                Assert.AreEqual(0, served.Length);
                Assert.AreEqual(0, later.Length);
                Assert.IsNull(savedWhileTrading, "not even as empty, though CacheAlways");
                Assert.AreEqual(0, settled.Length);
                Assert.AreEqual(0, fixture.ReadCbboDayFile(Put, Today).Length, "saved empty once settled and available, as CacheAlways says");
            }
        }

        [TestMethod]
        public async Task EnsureCachedAsync_RangeIntoToday_SavesYesterdayAndReportsTodayNotCached()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = CreateClient(fixture))
            {
                fixture.Databento.Add(Schema.ConsolidatedBBO1Min, CbboAt(Call, Yesterday.AddHours(14)));

                EnsureCachedReport report = await client.EnsureCachedAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call }, YesterdayStart, TodayEnd);

                Assert.AreEqual(1, report.Saved);
                Assert.AreEqual(1, report.PastAvailableEnd, "today is cut at the end");
                CollectionAssert.AreEqual(new[] { new KeyValuePair<string, DateTime>(Call, Today) }, new List<KeyValuePair<string, DateTime>>(report.NotCachedSymbolDays));
                AssertTodayNotSaved(fixture, "today is still trading");
            }
        }
    }
}
