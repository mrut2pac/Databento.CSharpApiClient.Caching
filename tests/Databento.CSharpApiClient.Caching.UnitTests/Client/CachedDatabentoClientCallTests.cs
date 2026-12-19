// Ignore Spelling: Cbbo Bbo Tcbbo Tbbo Ohlcv

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.UnitTests.Archive;
using Databento.CSharpApiClient.Caching.UnitTests.Cache;
using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static Databento.CSharpApiClient.Caching.UnitTests.Client.CachedClientFixture;

namespace Databento.CSharpApiClient.Caching.UnitTests.Client
{
    [TestClass]
    public sealed class CachedDatabentoClientCallTests
    {
        private static readonly string[] Symbols = { Call, Put };

        /// <summary>
        /// Each call for one symbol and for several, by the schema it serves: async on the client, and sync through the Databento client's extensions, which reach it through its interface
        /// </summary>
        private static readonly Dictionary<string, Func<CachedDatabentoClient, Task>[]> Calls = new()
        {
            [Schema.ConsolidatedBBO1Sec] = Of(
                c => c.GetCbbo1sAsync(Datasets.OpraPillar, Call, DayStart, DayEnd),
                c => c.GetCbbo1sAsync(Datasets.OpraPillar, Symbols, DayStart, DayEnd),
                c => c.GetCbbo1s(Datasets.OpraPillar, Call, DayStart, DayEnd),
                c => c.GetCbbo1s(Datasets.OpraPillar, Symbols, DayStart, DayEnd)),
            [Schema.ConsolidatedBBO1Min] = Of(
                c => c.GetCbbo1mAsync(Datasets.OpraPillar, Call, DayStart, DayEnd),
                c => c.GetCbbo1mAsync(Datasets.OpraPillar, Symbols, DayStart, DayEnd),
                c => c.GetCbbo1m(Datasets.OpraPillar, Call, DayStart, DayEnd),
                c => c.GetCbbo1m(Datasets.OpraPillar, Symbols, DayStart, DayEnd)),
            [Schema.Bbo1Sec] = Of(
                c => c.GetBbo1sAsync(Datasets.OpraPillar, Call, DayStart, DayEnd),
                c => c.GetBbo1sAsync(Datasets.OpraPillar, Symbols, DayStart, DayEnd),
                c => c.GetBbo1s(Datasets.OpraPillar, Call, DayStart, DayEnd),
                c => c.GetBbo1s(Datasets.OpraPillar, Symbols, DayStart, DayEnd)),
            [Schema.Bbo1Min] = Of(
                c => c.GetBbo1mAsync(Datasets.OpraPillar, Call, DayStart, DayEnd),
                c => c.GetBbo1mAsync(Datasets.OpraPillar, Symbols, DayStart, DayEnd),
                c => c.GetBbo1m(Datasets.OpraPillar, Call, DayStart, DayEnd),
                c => c.GetBbo1m(Datasets.OpraPillar, Symbols, DayStart, DayEnd)),
            [Schema.Tcbbo] = Of(
                c => c.GetTcbboAsync(Datasets.OpraPillar, Call, DayStart, DayEnd),
                c => c.GetTcbboAsync(Datasets.OpraPillar, Symbols, DayStart, DayEnd),
                c => c.GetTcbbo(Datasets.OpraPillar, Call, DayStart, DayEnd),
                c => c.GetTcbbo(Datasets.OpraPillar, Symbols, DayStart, DayEnd)),
            [Schema.Trades] = Of(
                c => c.GetTradesAsync(Datasets.OpraPillar, Call, DayStart, DayEnd),
                c => c.GetTradesAsync(Datasets.OpraPillar, Symbols, DayStart, DayEnd),
                c => c.GetTrades(Datasets.OpraPillar, Call, DayStart, DayEnd),
                c => c.GetTrades(Datasets.OpraPillar, Symbols, DayStart, DayEnd)),
            [Schema.Ohlcv1Sec] = Of(
                c => c.GetOhlcv1sAsync(Datasets.OpraPillar, Call, DayStart, DayEnd),
                c => c.GetOhlcv1sAsync(Datasets.OpraPillar, Symbols, DayStart, DayEnd),
                c => c.GetOhlcv1s(Datasets.OpraPillar, Call, DayStart, DayEnd),
                c => c.GetOhlcv1s(Datasets.OpraPillar, Symbols, DayStart, DayEnd)),
            [Schema.Ohlcv1Min] = Of(
                c => c.GetOhlcv1mAsync(Datasets.OpraPillar, Call, DayStart, DayEnd),
                c => c.GetOhlcv1mAsync(Datasets.OpraPillar, Symbols, DayStart, DayEnd),
                c => c.GetOhlcv1m(Datasets.OpraPillar, Call, DayStart, DayEnd),
                c => c.GetOhlcv1m(Datasets.OpraPillar, Symbols, DayStart, DayEnd)),
            [Schema.Ohlcv1Hour] = Of(
                c => c.GetOhlcv1hAsync(Datasets.OpraPillar, Call, DayStart, DayEnd),
                c => c.GetOhlcv1hAsync(Datasets.OpraPillar, Symbols, DayStart, DayEnd),
                c => c.GetOhlcv1h(Datasets.OpraPillar, Call, DayStart, DayEnd),
                c => c.GetOhlcv1h(Datasets.OpraPillar, Symbols, DayStart, DayEnd)),
            [Schema.Ohlcv1Day] = Of(
                c => c.GetOhlcv1dAsync(Datasets.OpraPillar, Call, DayStart, DayEnd),
                c => c.GetOhlcv1dAsync(Datasets.OpraPillar, Symbols, DayStart, DayEnd),
                c => c.GetOhlcv1d(Datasets.OpraPillar, Call, DayStart, DayEnd),
                c => c.GetOhlcv1d(Datasets.OpraPillar, Symbols, DayStart, DayEnd)),
            [Schema.Statistics] = Of(
                c => c.GetStatisticsAsync(Datasets.OpraPillar, Call, DayStart, DayEnd),
                c => c.GetStatisticsAsync(Datasets.OpraPillar, Symbols, DayStart, DayEnd),
                c => c.GetStatistics(Datasets.OpraPillar, Call, DayStart, DayEnd),
                c => c.GetStatistics(Datasets.OpraPillar, Symbols, DayStart, DayEnd)),
            [Schema.Tbbo] = Of(
                c => c.GetTbboAsync(Datasets.OpraPillar, Call, DayStart, DayEnd),
                c => c.GetTbboAsync(Datasets.OpraPillar, Symbols, DayStart, DayEnd),
                c => c.GetTbbo(Datasets.OpraPillar, Call, DayStart, DayEnd),
                c => c.GetTbbo(Datasets.OpraPillar, Symbols, DayStart, DayEnd)),
            [Schema.Imbalance] = Of(
                c => c.GetImbalanceAsync(Datasets.OpraPillar, Call, DayStart, DayEnd),
                c => c.GetImbalanceAsync(Datasets.OpraPillar, Symbols, DayStart, DayEnd),
                c => c.GetImbalance(Datasets.OpraPillar, Call, DayStart, DayEnd),
                c => c.GetImbalance(Datasets.OpraPillar, Symbols, DayStart, DayEnd)),
            [Schema.Status] = Of(
                c => c.GetStatusAsync(Datasets.OpraPillar, Call, DayStart, DayEnd),
                c => c.GetStatusAsync(Datasets.OpraPillar, Symbols, DayStart, DayEnd),
                c => c.GetStatus(Datasets.OpraPillar, Call, DayStart, DayEnd),
                c => c.GetStatus(Datasets.OpraPillar, Symbols, DayStart, DayEnd)),
            [Schema.Mbo] = Of(
                c => c.GetMboAsync(Datasets.OpraPillar, Call, DayStart, DayEnd),
                c => c.GetMboAsync(Datasets.OpraPillar, Symbols, DayStart, DayEnd),
                c => c.GetMbo(Datasets.OpraPillar, Call, DayStart, DayEnd),
                c => c.GetMbo(Datasets.OpraPillar, Symbols, DayStart, DayEnd)),
        };

        [TestMethod]
        public async Task EveryCall_AsksForItsSchemaAndSavesIntoItsFolder()
        {
            foreach(KeyValuePair<string, Func<CachedDatabentoClient, Task>[]> schema in Calls)
            {
                foreach(Func<CachedDatabentoClient, Task> call in schema.Value)
                {
                    using(CachedClientFixture fixture = new())
                    using(CachedDatabentoClient client = fixture.CreateClient(options => options.EmptyDayPolicy = EmptyDayPolicy.CacheAlways))
                    {
                        await call(client);

                        // mbo asks for a symbol-day per request, every other schema for every symbol at once
                        IReadOnlyList<FakeRequest> requests = fixture.Databento.TimeseriesRequests;
                        Assert.IsTrue(requests.Count > 0 && requests.All(request => request.Fields["schema"] == schema.Key), schema.Key);
                        if(schema.Key == Schema.Mbo)
                        {
                            Assert.IsTrue(requests.All(request => request.Symbols.Length == 1), schema.Key);
                        }
                        else
                        {
                            Assert.AreEqual(1, requests.Count, schema.Key);
                        }
                        Assert.IsTrue(System.IO.File.Exists(fixture.DayFilePath(schema.Key, Call, Day)), schema.Key);
                    }
                }
            }
        }

        [TestMethod]
        public async Task TbboImbalanceAndStatus_RecordReceivedJustAfterMidnight_IsCachedUnderTheDayItWasReceived()
        {
            // sent a microsecond before midnight and received one after: Databento and the cache both cut the day by ts_recv
            await AssertCutByReceiveTimeAsync<ITbboRecord, TbboRecordDbn>(Schema.Tbbo, (client, start, end) => client.GetTbboAsync(Datasets.XnasItch, Call, start, end));
            await AssertCutByReceiveTimeAsync<IImbalanceRecord, ImbalanceRecordDbn>(Schema.Imbalance, (client, start, end) => client.GetImbalanceAsync(Datasets.XnasItch, Call, start, end));
            await AssertCutByReceiveTimeAsync<IStatusRecord, StatusRecordDbn>(Schema.Status, (client, start, end) => client.GetStatusAsync(Datasets.XnasItch, Call, start, end));
        }

        [TestMethod]
        [DataRow(Schema.Tbbo)]
        [DataRow(Schema.Imbalance)]
        [DataRow(Schema.Status)]
        public async Task EnsureCachedAsync_TbboImbalanceOrStatus_SavesTheDay(string schema)
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient(options => options.EmptyDayPolicy = EmptyDayPolicy.CacheAlways))
            {
                EnsureCachedReport report = await client.EnsureCachedAsync(Datasets.XnasItch, schema, new[] { Call }, DayStart, DayEnd);

                Assert.AreEqual(schema, fixture.Databento.TimeseriesRequests.Single().Fields["schema"]);
                Assert.IsTrue(System.IO.File.Exists(fixture.DayFilePath(schema, Call, Day, Datasets.XnasItch)), schema);
                Assert.AreEqual(0, report.NotCachedSymbolDays.Count);
            }
        }

        [TestMethod]
        public void EveryPublicCall_IsCovered()
        {
            // the client has the async calls; their sync forms are extensions. The MBO stream has tests of its own, in CachedDatabentoClientMboTests
            int covered = Calls.Values.Sum(calls => calls.Length) / 2;
            int calls = typeof(CachedDatabentoClient)
                .GetMethods()
                .Count(method => method.DeclaringType == typeof(CachedDatabentoClient)
                    && method.Name.StartsWith("Get", StringComparison.Ordinal)
                    && method.GetParameters().Any(parameter => parameter.ParameterType == typeof(CacheMode)));

            Assert.AreEqual(calls, covered);
        }

        [TestMethod]
        public async Task GetCbbo1mAsync_SymbolsMissingOtherDays_AskForEachSpanApart()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                fixture.Cache.SaveDayFile(CacheFixture.Opra, CacheFixture.Cbbo, Call, Day, Cbbo(Call, Day, 1));
                fixture.Databento.Add(Schema.ConsolidatedBBO1Min, Cbbo(Call, Day.AddDays(1), 1), Cbbo(Put, Day, 1), Cbbo(Put, Day.AddDays(1), 1));

                ICbboRecord[] served = await client.GetCbbo1mAsync(Datasets.OpraPillar, Symbols, DayStart, DayStart.AddDays(2));

                Assert.AreEqual(4, served.Length);
                IReadOnlyList<FakeRequest> requests = fixture.Databento.TimeseriesRequests;
                Assert.AreEqual(2, requests.Count);
                FakeRequest callRequest = requests.Single(request => request.Symbols.SequenceEqual(new[] { Call }));
                FakeRequest putRequest = requests.Single(request => request.Symbols.SequenceEqual(new[] { Put }));
                Assert.AreEqual(DayStart.AddDays(1), callRequest.StartUtc);
                Assert.AreEqual(DayStart, putRequest.StartUtc);
            }
        }

        [TestMethod]
        public async Task GetCbbo1mAsync_AnswerHoldsASymbolNotAskedFor_ItsRecordsAreLeftOut()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                string other = "SPXW  261016C06700000";
                fixture.Databento.List(other);
                IRecord[] answer = { Cbbo(Call, Day, 1), Cbbo(Put, Day, 2) };
                fixture.Databento.Respond = request => request.EndpointPath == "timeseries.get_range" ? AnswerMappingPutToo(request, answer) : null;

                ICbboRecord[] served = await client.GetCbbo1mAsync(Datasets.OpraPillar, new[] { Call, other }, DayStart, DayEnd);

                CollectionAssert.AreEqual(new[] { Call }, served.Select(record => record.Symbol).ToArray());
                Assert.IsNull(fixture.ReadCbboDayFile(Put, Day));
            }
        }

        private static Func<CachedDatabentoClient, Task>[] Of(
            Func<CachedDatabentoClient, Task> oneAsync,
            Func<CachedDatabentoClient, Task> severalAsync,
            Func<CachedDatabentoClient, object> one,
            Func<CachedDatabentoClient, object> several)
        {
            return new Func<CachedDatabentoClient, Task>[] { oneAsync, severalAsync, client => Task.FromResult(one(client)), client => Task.FromResult(several(client)) };
        }

        /// <summary>
        /// Answers a CBBO request with records whose metadata maps the put as well as the symbols asked for, so its record arrives with a symbol not asked for
        /// </summary>
        private static HttpResponseMessage AnswerMappingPutToo(FakeRequest request, IRecord[] answer)
        {
            string asked = request.Fields["symbols"];
            request.Fields["symbols"] = asked + "," + Put;
            try
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(FakeDbnStream.Build(request, Schema.ConsolidatedBBO1Min, answer)) };
            }
            finally
            {
                request.Fields["symbols"] = asked;
            }
        }

        private static async Task AssertCutByReceiveTimeAsync<TSource, TRecord>(string schema, Func<CachedDatabentoClient, DateTimeOffset, DateTimeOffset, Task<TSource[]>> get)
            where TSource : class, IRecord
            where TRecord : class, TSource, new()
        {
            TRecord record = ArchiveTestRecords.CreateFullyPopulated<TRecord>(1);
            typeof(TRecord).GetProperty(nameof(IRecord.Symbol)).SetValue(record, Call);
            typeof(TRecord).GetProperty(nameof(IRecord.TsEventUtc)).SetValue(record, Day.AddTicks(-10));
            typeof(TRecord).GetProperty("TsReceivedUtc").SetValue(record, Day.AddTicks(10));
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient(options => options.EmptyDayPolicy = EmptyDayPolicy.CacheAlways))
            {
                fixture.Databento.Add(schema, record);

                TSource[] served = await get(client, DayStart, DayEnd);

                Assert.AreEqual(1, served.Length, schema);
                Assert.AreEqual(1, TestDayFiles.Read(fixture.DayFilePath(schema, Call, Day, Datasets.XnasItch), schema).Length, schema + ": the day it was received");
                Assert.AreEqual(0, (await get(client, DayStart.AddDays(-1), DayStart)).Length, schema + ": not the day it was sent");
            }
        }
    }
}
