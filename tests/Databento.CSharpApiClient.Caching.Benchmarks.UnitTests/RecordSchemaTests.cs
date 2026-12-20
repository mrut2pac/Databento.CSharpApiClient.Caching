// Ignore Spelling: Mbo

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.DataModel;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.Benchmarks.UnitTests
{
    [TestClass]
    public sealed class RecordSchemaTests
    {
        private static readonly DateTime Day = new(2026, 10, 16, 0, 0, 0, DateTimeKind.Utc);

        private static readonly RecordSchema Mbo = RecordSchema.Get("mbo");

        [TestMethod]
        public void IsOrderBook_IsMboAlone()
        {
            Assert.IsTrue(Mbo.IsOrderBook);
            Assert.IsFalse(RecordSchema.Get("cbbo-1m").IsOrderBook);
            Assert.IsFalse(RecordSchema.Get("bbo-1m").IsOrderBook);
        }

        [TestMethod]
        public async Task ReadDayFileHourAsync_CutsTheHourByReceiveTime_ARecordReceivedOnTheHourStartingIt()
        {
            using TestCache cache = new();
            string path = cache.WriteMbo("ESZ6", Day, 3000, TimeSpan.FromSeconds(10));

            IRecord[] thirteen = await Mbo.ReadDayFileHourAsync(path, Hour(13), CancellationToken.None);
            IRecord[] fourteen = await Mbo.ReadDayFileHourAsync(path, Hour(14), CancellationToken.None);

            // events from 13:30:00, each received 10 seconds later: the 13:59:50 event is received at 14:00:00, so it is the 14:00 hour's first
            Assert.AreEqual(179, thirteen.Length);
            Assert.AreEqual(Day.AddHours(13).AddMinutes(59).AddSeconds(40), thirteen[^1].TsEventUtc);
            Assert.AreEqual(360, fourteen.Length);
            Assert.AreEqual(Day.AddHours(13).AddMinutes(59).AddSeconds(50), fourteen[0].TsEventUtc);
        }

        [TestMethod]
        public async Task InHour_CutsAsTheDayFileHourReadDoes()
        {
            using TestCache cache = new();
            string path = cache.WriteMbo("ESZ6", Day, 3000, TimeSpan.FromSeconds(10));
            IRecord[] day = await Mbo.ReadDayFileAsync(path, CancellationToken.None);

            foreach(int hour in new[] { 0, 13, 14, 21, 23 })
            {
                IRecord[] read = await Mbo.ReadDayFileHourAsync(path, Hour(hour), CancellationToken.None);
                CollectionAssert.AreEqual(read.Select(record => record.TsEventUtc).ToArray(), Mbo.InHour(day, Hour(hour)).Select(record => record.TsEventUtc).ToArray(), Invariant($"hour {hour}"));
            }
        }

        [TestMethod]
        public async Task StreamCachedAsync_CountsTheHourAsItsDayFileCutsIt_KeepingTheRecordsOnlyForACheck()
        {
            using TestCache cache = new();
            string path = cache.WriteMbo("ESZ6", Day, 3000, TimeSpan.FromSeconds(10));
            IRecord[] expected = await Mbo.ReadDayFileHourAsync(path, Hour(14), CancellationToken.None);
            using CachedDatabentoClient client = new(new CachedDatabentoClientOptions { CacheRoot = cache.Root, Role = CacheRole.Offline });

            StreamedRead counted = await Mbo.StreamCachedAsync(client, Hour(14), false, CancellationToken.None);
            StreamedRead kept = await Mbo.StreamCachedAsync(client, Hour(14), true, CancellationToken.None);

            Assert.AreEqual(expected.Length, counted.Count);
            Assert.IsNull(counted.Records, "a timed read keeps none of its records");
            Assert.AreEqual(expected.Length, kept.Count);
            CollectionAssert.AreEqual(expected.Select(record => record.TsEventUtc).ToArray(), kept.Records.Select(record => record.TsEventUtc).ToArray());
        }

        [TestMethod]
        public async Task StreamCachedAsync_SchemaReadADayAtATime_Throws()
        {
            using TestCache cache = new();
            using CachedDatabentoClient client = new(new CachedDatabentoClientOptions { CacheRoot = cache.Root, Role = CacheRole.Offline });

            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => RecordSchema.Get("cbbo-1m").StreamCachedAsync(client, Hour(14), false, CancellationToken.None));
        }

        private static SymbolHour Hour(int hour)
        {
            return new SymbolHour(new SymbolDay("GLBX.MDP3", "mbo", "ESZ6", Day), Day.AddHours(hour));
        }
    }
}
