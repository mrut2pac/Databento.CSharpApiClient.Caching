using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.Benchmarks.UnitTests
{
    [TestClass]
    public sealed class HourPicksTests
    {
        private static readonly SymbolDay[] SymbolDays =
        {
            new("GLBX.MDP3", "mbo", "ESZ6", new DateTime(2026, 10, 15, 0, 0, 0, DateTimeKind.Utc)),
            new("GLBX.MDP3", "mbo", "ESZ6", new DateTime(2026, 10, 16, 0, 0, 0, DateTimeKind.Utc)),
            new("GLBX.MDP3", "mbo", "NQZ6", new DateTime(2026, 10, 16, 0, 0, 0, DateTimeKind.Utc)),
        };

        [TestMethod]
        public void PickRandom_SameSeed_PicksTheSameWholeHoursOfTheListedSymbolDays()
        {
            List<SymbolHour> picked = HourPicks.PickRandom(SymbolDays, 200, 7);

            Assert.AreEqual(200, picked.Count);
            CollectionAssert.AreEqual(picked, HourPicks.PickRandom(SymbolDays, 200, 7));
            CollectionAssert.AreNotEqual(picked, HourPicks.PickRandom(SymbolDays, 200, 8));
            foreach(SymbolHour hour in picked)
            {
                CollectionAssert.Contains(SymbolDays, hour.SymbolDay);
                AssertWholeHourOfItsDay(hour);
            }

            // every hour of the day can be picked, the first and the last among them
            Assert.AreEqual(24, picked.Select(hour => hour.StartUtc.Hour).Distinct().Count());
        }

        [TestMethod]
        public void PickSequential_PicksRunsOfConsecutiveHoursOfOneSymbolDay_NonePastItsDay()
        {
            List<SymbolHour> picked = HourPicks.PickSequential(SymbolDays, 200, 7);

            Assert.AreEqual(200, picked.Count);
            CollectionAssert.AreEqual(picked, HourPicks.PickSequential(SymbolDays, 200, 7));
            int runs = 1;
            for(int index = 0; index < picked.Count; ++index)
            {
                AssertWholeHourOfItsDay(picked[index]);
                if(index > 0 && (picked[index].SymbolDay != picked[index - 1].SymbolDay || picked[index].StartUtc != picked[index - 1].EndUtc))
                {
                    ++runs;
                }
            }

            // a run starts at an hour picked at random and goes on to the end of its day, so 200 hours take more than 8 runs of a whole day
            Assert.IsTrue(runs > 200 / 24, Invariant($"{runs} runs"));
            Assert.IsTrue(runs < 200, Invariant($"{runs} runs: most hours follow the one before"));
        }

        [TestMethod]
        public void PickSequential_FewerHoursThanARun_StopsAtTheCount()
        {
            Assert.AreEqual(3, HourPicks.PickSequential(SymbolDays, 3, 7).Count);
        }

        [TestMethod]
        public void SymbolHour_EndsAnHourAfterItStarts()
        {
            SymbolHour hour = new(SymbolDays[0], SymbolDays[0].Day.AddHours(23));

            Assert.AreEqual(SymbolDays[0].Day.AddDays(1), hour.EndUtc);
        }

        private static void AssertWholeHourOfItsDay(SymbolHour hour)
        {
            Assert.AreEqual(0, hour.StartUtc.Ticks % TimeSpan.TicksPerHour, hour.ToString());
            Assert.AreEqual(hour.SymbolDay.Day, hour.StartUtc.Date, hour.ToString());
            Assert.AreEqual(DateTimeKind.Utc, hour.StartUtc.Kind);
        }
    }
}
