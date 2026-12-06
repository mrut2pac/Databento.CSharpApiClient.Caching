using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.Benchmarks.UnitTests
{
    [TestClass]
    public sealed class TransportResponsesTests
    {
        private static readonly DateTime March3 = new(2025, 3, 3, 0, 0, 0, DateTimeKind.Utc);

        private static readonly DateTime March4 = new(2025, 3, 4, 0, 0, 0, DateTimeKind.Utc);

        private static readonly DateTime April1 = new(2025, 4, 1, 0, 0, 0, DateTimeKind.Utc);

        [TestMethod]
        public void Pick_OptionsOfOneMinute_GivesAnHourADayAMonthAndAChainShape()
        {
            SchemaGroup group = Group("cbbo-1m", ("SPXW  250306C05000000", March3), ("SPXW  250306P05000000", March3), ("SPY   250306C00500000", March3), ("SPXW  250306C05000000", March4));

            IReadOnlyList<TransportShape> shapes = TransportResponses.Pick(group, 10, 1);

            CollectionAssert.AreEqual(new[] { "hour", "day", "month", "chain" }, shapes.Select(shape => shape.Name).ToArray());
        }

        [TestMethod]
        public void Pick_Day_IsOneSymbolDayEach_NoneTwice_AndNoMoreThanThereAre()
        {
            SchemaGroup group = Group("bbo-1m", ("MESH5", March3), ("MESM5", March3), ("MESH5", March4));

            TransportShape day = TransportResponses.Pick(group, 10, 1).Single(shape => shape.Name == "day");

            Assert.AreEqual(3, day.Responses.Count);
            Assert.IsTrue(day.Responses.All(response => response.Count == 1));
            Assert.AreEqual(3, day.Responses.Select(response => response[0]).Distinct().Count());
        }

        [TestMethod]
        public void Pick_OneSecondData_GivesAnHourADayAndAMonth()
        {
            SchemaGroup group = Group("cbbo-1s", ("SPXW  250306C05000000", March3), ("SPXW  250306C05000000", March4));

            IReadOnlyList<TransportShape> shapes = TransportResponses.Pick(group, 10, 1);

            CollectionAssert.AreEqual(new[] { "hour", "day", "month" }, shapes.Select(shape => shape.Name).ToArray());
            Assert.IsTrue(shapes[0].Responses.All(response => response.Count == 1));
            Assert.AreEqual(2, shapes[0].Responses.Count);
        }

        [TestMethod]
        public void Pick_Day_TakesTheCountAsked()
        {
            SchemaGroup group = Group("bbo-1m", ("MESH5", March3), ("MESM5", March3), ("MESH5", March4));

            TransportShape day = TransportResponses.Pick(group, 2, 1).Single(shape => shape.Name == "day");

            Assert.AreEqual(2, day.Responses.Count);
        }

        [TestMethod]
        public void Pick_Month_IsEachSymbolsDaysOfOneMonth_InDayOrder()
        {
            SchemaGroup group = Group("bbo-1m", ("MESH5", March4), ("MESH5", March3), ("MESH5", April1), ("MESM5", March3));

            TransportShape month = TransportResponses.Pick(group, 10, 1).Single(shape => shape.Name == "month");

            Assert.AreEqual(3, month.Responses.Count);
            IReadOnlyList<SymbolDay> march = month.Responses.Single(response => response[0].Symbol == "MESH5" && response[0].Day.Month == 3);
            CollectionAssert.AreEqual(new[] { March3, March4 }, march.Select(symbolDay => symbolDay.Day).ToArray());
        }

        [TestMethod]
        public void Pick_Chain_IsEveryContractOfARootOnADay()
        {
            SchemaGroup group = Group("cbbo-1m", ("SPXW  250306C05000000", March3), ("SPXW  250306P05000000", March3), ("SPY   250306C00500000", March3), ("SPXW  250306C05000000", March4));

            TransportShape chain = TransportResponses.Pick(group, 10, 1).Single(shape => shape.Name == "chain");

            Assert.AreEqual(3, chain.Responses.Count);
            IReadOnlyList<SymbolDay> spxw = chain.Responses.Single(response => response.Count == 2);
            Assert.IsTrue(spxw.All(symbolDay => symbolDay.Symbol.StartsWith("SPXW", StringComparison.Ordinal) && symbolDay.Day == March3));
        }

        [TestMethod]
        public void Pick_Futures_HaveNoChain()
        {
            SchemaGroup group = Group("bbo-1m", ("MESH5", March3), ("MESM5", March3));

            Assert.IsFalse(TransportResponses.Pick(group, 10, 1).Any(shape => shape.Name == "chain"));
        }

        [TestMethod]
        public void Pick_OptionsOfOneSecond_HaveNoChain()
        {
            // a whole chain's 1-second day is gigabytes, more than one response holds in memory
            SchemaGroup group = Group("cbbo-1s", ("SPXW  250306C05000000", March3), ("SPXW  250306P05000000", March3));

            Assert.IsFalse(TransportResponses.Pick(group, 10, 1).Any(shape => shape.Name == "chain"));
        }

        [TestMethod]
        public void Pick_OptionTrades_HaveNoChain()
        {
            // a tick schema's chain day is as large as a 1-second one's
            SchemaGroup group = Group("trades", ("SPXW  250306C05000000", March3), ("SPXW  250306P05000000", March3));

            Assert.IsFalse(TransportResponses.Pick(group, 10, 1).Any(shape => shape.Name == "chain"));
        }

        [TestMethod]
        public void Pick_TheSameSeed_PicksTheSame_AndAnotherSeedOtherwise()
        {
            SchemaGroup group = Group("bbo-1m", Enumerable.Range(0, 50).Select(index => (Invariant($"MES{index:D2}"), March3)).ToArray());

            string[] first = Symbols(TransportResponses.Pick(group, 5, 7));
            string[] again = Symbols(TransportResponses.Pick(group, 5, 7));
            string[] other = Symbols(TransportResponses.Pick(group, 5, 8));

            CollectionAssert.AreEqual(first, again);
            CollectionAssert.AreNotEqual(first, other);
        }

        private static string[] Symbols(IReadOnlyList<TransportShape> shapes)
        {
            return shapes.Single(shape => shape.Name == "day").Responses.Select(response => response[0].Symbol).ToArray();
        }

        private static SchemaGroup Group(string schema, params (string Symbol, DateTime Day)[] symbolDays)
        {
            string dataset = schema.StartsWith("cbbo", StringComparison.Ordinal) ? TestCache.Opra : TestCache.Globex;
            return new SchemaGroup(
                dataset,
                schema,
                symbolDays.Select(symbolDay => new SymbolDay(dataset, schema, symbolDay.Symbol, symbolDay.Day))
                    .OrderBy(symbolDay => symbolDay.Day)
                    .ThenBy(symbolDay => symbolDay.Symbol, StringComparer.Ordinal)
                    .ToArray());
        }
    }
}
