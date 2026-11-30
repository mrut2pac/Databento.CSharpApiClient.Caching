using System;

using Databento.CSharpApiClient.Caching.Compaction;
using Databento.CSharpApiClient.Caching.Progress;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests.Progress
{
    /// <summary>
    /// Groups run at once hold part of the run's work until they end: they are credited with the time each has run at a finished group's
    /// pace, at most 95%, so the estimate is not long by the work in flight, and a group just started is credited nothing
    /// </summary>
    [TestClass]
    public class RunningGroupsTests
    {
        [TestMethod]
        public void CreditBytes_NothingFinished_IsNothing()
        {
            RunningGroups running = new();
            running.Start(1, TimeSpan.Zero, 1_000);

            Assert.AreEqual(0L, running.CreditBytes(TimeSpan.FromMinutes(5)), "no pace is known yet");
        }

        [TestMethod]
        public void CreditBytes_RunningGroups_TheTimeEachHasRunAtTheFinishedPace()
        {
            // a group of 1,000 bytes took 100 s: 10 bytes a second; one running for 30 s has read about 300, one just started nothing
            RunningGroups running = new();
            running.Start(1, TimeSpan.Zero, 1_000);
            running.End(1, TimeSpan.FromSeconds(100), 1_000);
            running.Start(2, TimeSpan.FromSeconds(70), 1_000);
            running.Start(3, TimeSpan.FromSeconds(100), 1_000);

            Assert.AreEqual(300L, running.CreditBytes(TimeSpan.FromSeconds(100)));
        }

        [TestMethod]
        public void CreditBytes_GroupRunningLongerThanThePace_NeverCountedDone()
        {
            RunningGroups running = new();
            running.Start(1, TimeSpan.Zero, 1_000);
            running.End(1, TimeSpan.FromSeconds(100), 1_000);
            running.Start(2, TimeSpan.FromSeconds(100), 1_000);

            Assert.AreEqual(950L, running.CreditBytes(TimeSpan.FromSeconds(1_000)), "95% at most");
        }

        [TestMethod]
        public void CreditThousandthsOfGroups_RunningGroups_TheTimeEachHasRunAgainstAFinishedGroup()
        {
            RunningGroups running = new();
            running.Start(1, TimeSpan.Zero, 0);
            running.End(1, TimeSpan.FromSeconds(100), 0);
            running.Start(2, TimeSpan.FromSeconds(50), 0);

            Assert.AreEqual(500L, running.CreditThousandthsOfGroups(TimeSpan.FromSeconds(100)), "half a group");
        }

        [TestMethod]
        public void CompactionProgress_EightGroupsAtOnce_EstimatesTheWorkInFlight()
        {
            // 40 groups of 1,000 bytes, 80 s each, 8 at once, started 10 s apart: one ends every 10 s from 80 s, and the run ends at 470 s.
            // At the 10th end (170 s) 300 s are left; counting finished groups only, with 8 in flight, the estimate would say about 510 s
            CompactionProgress progress = new(40, 0, 40_000);
            int started = 0;
            int ended = 0;
            ArchiveCompactionProgress last = null;
            for(int second = 0; second <= 170; second += 10)
            {
                TimeSpan now = TimeSpan.FromSeconds(second);
                while(ended < 40 && ended < started && (ended * 10) + 80 <= second)
                {
                    ++ended;
                    last = progress.EndGroup("folder", "SPXW.OPT", 0, 1_000, ended, now);
                }

                while(started < 40 && started - ended < 8 && started * 10 <= second)
                {
                    ++started;
                    progress.StartGroup("folder", "SPXW.OPT", 0, now, 1_000);
                }
            }

            Assert.AreEqual(10, last.GroupsFinished);
            TimeSpan remaining = last.EstimatedRemaining.Value;
            // the steady pace says 265 s; the run's last 70 s have fewer than 8 groups at once, which no pace of the run so far shows
            Assert.IsTrue(Math.Abs(remaining.TotalSeconds - 300) <= 45, Invariant($"within 15% of the 300 s left, not {remaining.TotalSeconds:N0}"));
        }
    }
}
