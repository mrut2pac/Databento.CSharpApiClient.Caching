using System;
using System.Threading.Tasks;

using Databento.CSharpApiClient.DataModel;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.IntegrationTests
{
    /// <summary>
    /// Downloads one whole UTC day of every schema the cache holds, and checks the day against Databento: the cache files a record under the UTC date of the timestamp Databento
    /// filters a range on, so a day must hold exactly the records Databento counts for it.
    /// </summary>
    [TestClass]
    public sealed class CachedSchemaLiveTests : LiveTestBase
    {
        [TestMethod]
        [DataRow(Datasets.OpraPillar, "cbbo-1s", SpxwCall)]
        [DataRow(Datasets.OpraPillar, "cbbo-1m", SpxwCall)]
        [DataRow(Datasets.OpraPillar, "tcbbo", SpxwCall)]
        [DataRow(Datasets.OpraPillar, "statistics", SpxwCall)]
        [DataRow(Datasets.XnasItch, "trades", "QQQM")]
        [DataRow(Datasets.XnasItch, "bbo-1s", "SPY")]
        [DataRow(Datasets.XnasItch, "bbo-1m", "SPY")]
        [DataRow(Datasets.XnasItch, "ohlcv-1s", "SPY")]
        [DataRow(Datasets.XnasItch, "ohlcv-1m", "SPY")]
        [DataRow(Datasets.XnasItch, "ohlcv-1h", "SPY")]
        [DataRow(Datasets.XnasItch, "ohlcv-1d", "SPY")]
        [DataRow(Datasets.XnasItch, "tbbo", "QQQM")]
        [DataRow(Datasets.XnasItch, "imbalance", "QQQ")]
        [DataRow(Datasets.XnasItch, "status", "SPY")]
        public async Task WholeDay_HoldsExactlyTheRecordsDatabentoCountsForTheDay(string dataset, string schema, string symbol)
        {
            DateTimeOffset end = Day.AddDays(1);
            await LiveBudget.ChargeAsync(this.Reference, dataset, schema, new[] { symbol }, Day, end).ConfigureAwait(false);

            CachedDatabentoClient client = this.OpenClient(this.NewFolder(), out CountingTransport requests);

            IRecord[] served = await LiveSchemas.GetAsync(client, schema, dataset, symbol, Day, end).ConfigureAwait(false);
            long counted = await this.Reference.GetRecordCountAsync(dataset, new[] { symbol }, schema, Day, end).ConfigureAwait(false);

            // the cache trims a day by its own day stamp, so a stamp other than Databento's range filter shows up as a different count
            Assert.IsTrue(served.Length > 0, "The day must have records, or the test proves nothing.");
            Assert.AreEqual(counted, served.Length, "Databento's count for the day");
            Assert.AreEqual(1, requests.Count("timeseries.get_range"), "The day is downloaded once.");

            int sentBefore = requests.Total;
            requests.ForbidDownloads();
            IRecord[] again = await LiveSchemas.GetAsync(client, schema, dataset, symbol, Day, end).ConfigureAwait(false);

            Assert.AreEqual(sentBefore, requests.Total, "A day the cache holds is served without asking Databento.");
            CollectionAssert.AreEqual(AsText(served), AsText(again));
        }
    }
}
