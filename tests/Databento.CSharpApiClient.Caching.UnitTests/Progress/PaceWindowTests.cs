using System;

using Databento.CSharpApiClient.Caching.Compaction;
using Databento.CSharpApiClient.Caching.Progress;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests.Progress
{
    /// <summary>
    /// The time left by a run's recent pace, its last 200 samples, rather than its average since the start, which a run whose early steps were quick keeps far too short to its end
    /// </summary>
    [TestClass]
    public class PaceWindowTests
    {
        [TestMethod]
        public void Remaining_QuickStepsThenSlowOnes_GoesByTheRecentPace()
        {
            // 1,000 steps of a second, then 300 of ten seconds: 100 left take 1,000 s at the recent pace, where the average since the start
            // says about 308
            PaceWindow pace = new();
            TimeSpan elapsed = TimeSpan.Zero;
            long done = 0;
            for(int i = 0; i < 1000; ++i)
            {
                elapsed += TimeSpan.FromSeconds(1);
                pace.Add(elapsed, ++done);
            }

            for(int i = 0; i < 300; ++i)
            {
                elapsed += TimeSpan.FromSeconds(10);
                pace.Add(elapsed, ++done);
            }

            Assert.AreEqual(TimeSpan.FromSeconds(1_000), pace.Remaining(done, 1_400));
        }

        [TestMethod]
        public void Remaining_ManyQuickSteps_GoesByTheLastTwoMinutes_NotTheLastFewSeconds()
        {
            // 18,000 steps of 10 ms and 1 each, then a burst of 100 steps of 100 each: 200 samples span the last 2 seconds, which the burst rules,
            // and would make the 72,000 left take 14 s; the last two minutes, 21,900 done in 120 s, make them take 395 s
            PaceWindow pace = new();
            TimeSpan elapsed = TimeSpan.Zero;
            long done = 0;
            for(int i = 0; i < 18_000; ++i)
            {
                elapsed += TimeSpan.FromMilliseconds(10);
                pace.Add(elapsed, ++done);
            }

            for(int i = 0; i < 100; ++i)
            {
                elapsed += TimeSpan.FromMilliseconds(10);
                done += 100;
                pace.Add(elapsed, done);
            }

            TimeSpan remaining = pace.Remaining(done, 100_000).Value;
            Assert.IsTrue(remaining > TimeSpan.FromSeconds(380) && remaining < TimeSpan.FromSeconds(410), remaining.ToString());
        }

        [TestMethod]
        public void Remaining_FewerSamplesThanTheWindow_GoesByThePaceSinceTheStart()
        {
            PaceWindow pace = new();
            pace.Add(TimeSpan.FromMinutes(10), 250);

            Assert.AreEqual(TimeSpan.FromMinutes(30), pace.Remaining(250, 1_000), "a quarter in 10 minutes, three quarters left");
        }

        [TestMethod]
        public void Remaining_WorkWeighsAsItCosts_NotByTheStep()
        {
            // a throughput: a step of 900 bytes and one of 100 are told by their bytes
            PaceWindow pace = new();
            pace.Add(TimeSpan.FromSeconds(9), 900);
            pace.Add(TimeSpan.FromSeconds(10), 1_000);

            Assert.AreEqual(TimeSpan.FromSeconds(10), pace.Remaining(1_000, 2_000));
        }

        [TestMethod]
        public void Remaining_StepsRunAtOnce_GoesByThePaceBetweenTheirEndsNotFromTheStart()
        {
            // 8 steps of 80 s each run at once, ending every 10 s from 80 s: the pace is 1 step per 10 s, as between the ends; from the
            // start, with nothing yet in flight, it would look like 1 per 20 s at the 8th end
            PaceWindow pace = new();
            for(int done = 1; done <= 8; ++done)
            {
                pace.Add(TimeSpan.FromSeconds(70 + (10 * done)), done);
            }

            Assert.AreEqual(TimeSpan.FromSeconds(280), pace.Remaining(8, 36), "28 left at 10 s each");
        }

        [TestMethod]
        public void Remaining_NothingDone_IsNotKnown()
        {
            Assert.IsNull(new PaceWindow().Remaining(0, 1_000));
        }

        [TestMethod]
        public void Remaining_StepsThatAllEndedAtOnce_GoByTheRunsAverage()
        {
            PaceWindow pace = new(capacity: 2);
            pace.Add(TimeSpan.FromMinutes(10), 100);
            pace.Add(TimeSpan.FromMinutes(10), 200);
            pace.Add(TimeSpan.FromMinutes(10), 300);

            Assert.AreEqual(TimeSpan.FromMinutes(10), pace.Remaining(300, 600), "the window spans no time: the run's own average");
        }

        [TestMethod]
        public void Remaining_NoTimeMeasured_NothingLeftToWaitFor()
        {
            PaceWindow pace = new();
            pace.Add(TimeSpan.Zero, 100);

            Assert.AreEqual(TimeSpan.Zero, pace.Remaining(100, 1_000));
        }

        [TestMethod]
        public void Remaining_MoreDoneThanPlanned_NeverNegative()
        {
            PaceWindow pace = new();
            pace.Add(TimeSpan.FromMinutes(1), 1_500);

            Assert.AreEqual(TimeSpan.Zero, pace.Remaining(1_500, 1_000));
        }

        [TestMethod]
        public void CompactionProgress_GroupsSlowingDown_EstimatesByTheRecentGroups()
        {
            // the cache's later months are larger: the estimate must follow them, not the quick months at the start
            CompactionProgress progress = new(700, 0, 700);
            TimeSpan elapsed = TimeSpan.Zero;
            for(int group = 1; group <= 600; ++group)
            {
                progress.StartGroup("folder", "SPXW.OPT", 0, elapsed);
                elapsed += TimeSpan.FromSeconds(group <= 300 ? 1 : 10);
                progress.EndGroup("folder", "SPXW.OPT", 0, 1, group, elapsed);
            }

            ArchiveCompactionProgress started = progress.StartGroup("folder", "SPXW.OPT", 0, elapsed);

            Assert.AreEqual(TimeSpan.FromSeconds(1_000), started.EstimatedRemaining, "100 groups left at the last 200's ten seconds each");
        }
    }
}
