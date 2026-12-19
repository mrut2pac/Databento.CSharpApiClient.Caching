using System;
using System.Linq;
using System.Threading.Tasks;

using Databento.CSharpApiClient.DataModel;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.IntegrationTests
{
    /// <summary>
    /// Reads 20 minutes of market-by-order records for an ES back month, which the cache downloads as the whole symbol-day, about a cent, into its <c>.dbnday</c> file, checks the 20 minutes
    /// and the day against Databento's counts and the 20 minutes against the day, then serves both again from the cache without asking Databento.
    /// </summary>
    [TestClass]
    public sealed class CachedMboLiveTests : LiveTestBase
    {
        // a back month: its book is ES's, at a fraction of the front month's size
        private const string BackMonth = "ESH6";

        [TestMethod]
        public async Task TwentyMinutes_AreServedFromTheirDownloadedDay_AndBothHoldExactlyTheRecordsDatabentoCounts()
        {
            // Databento counts in 10-minute units, widening a range to them, so the window starts and ends on them for its count to be exact
            DateTimeOffset end = Day.AddDays(1);
            DateTimeOffset windowStart = Day.AddHours(14).AddMinutes(30);
            DateTimeOffset windowEnd = windowStart.AddMinutes(20);
            string[] symbols = { BackMonth };
            await LiveBudget.ChargeAsync(this.Reference, Datasets.GlbxMdp3, "mbo", symbols, Day, end).ConfigureAwait(false);

            CachedDatabentoClient client = this.OpenClient(this.NewFolder(), out CountingTransport requests);

            IMboRecord[] window = await client.GetMboAsync(Datasets.GlbxMdp3, BackMonth, windowStart, windowEnd).ConfigureAwait(false);
            long windowCounted = await this.Reference.GetRecordCountAsync(Datasets.GlbxMdp3, symbols, "mbo", windowStart, windowEnd).ConfigureAwait(false);
            long dayCounted = await this.Reference.GetRecordCountAsync(Datasets.GlbxMdp3, symbols, "mbo", Day, end).ConfigureAwait(false);

            Assert.IsTrue(window.Length > 0, "The 20 minutes must have records, or the test proves nothing.");
            Assert.AreEqual(windowCounted, window.Length, "Databento's count for the 20 minutes");
            Assert.IsTrue(window.All(record => record.Symbol == BackMonth && record.TsReceivedUtc >= windowStart.UtcDateTime && record.TsReceivedUtc < windowEnd.UtcDateTime),
                "Every record is the symbol's, received in the 20 minutes.");
            Assert.AreEqual(1, requests.Count("timeseries.get_range"), "The day is downloaded once, whole.");

            int sentBefore = requests.Total;
            requests.ForbidDownloads();
            IMboRecord[] day = await client.GetMboAsync(Datasets.GlbxMdp3, BackMonth, Day, end, CacheMode.CacheOnly).ConfigureAwait(false);
            IMboRecord[] windowAgain = await client.GetMboAsync(Datasets.GlbxMdp3, BackMonth, windowStart, windowEnd, CacheMode.CacheOnly).ConfigureAwait(false);

            Assert.AreEqual(sentBefore, requests.Total, "A day the cache holds is served without asking Databento.");
            Assert.AreEqual(dayCounted, day.Length, "Databento's count for the day");
            IMboRecord[] dayWindow = day.Where(record => record.TsReceivedUtc >= windowStart.UtcDateTime && record.TsReceivedUtc < windowEnd.UtcDateTime).ToArray();
            CollectionAssert.AreEqual(AsText(dayWindow), AsText(window), "The 20 minutes of the day");
            CollectionAssert.AreEqual(AsText(window), AsText(windowAgain));
        }
    }
}
