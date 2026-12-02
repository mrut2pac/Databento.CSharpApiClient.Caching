using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Progress;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests.Progress
{
    /// <summary>
    /// The bytes a run step streams told about a thousand times at most, at every size, and the percent and estimate made of them
    /// </summary>
    [TestClass]
    public class ByteProgressTests
    {
        [TestMethod]
        public void Add_OneByteAtATime_TellsOnceEachThousandth()
        {
            List<long> told = new();
            ByteProgress progress = new(1_000_000, told.Add);

            for(int i = 0; i < 1_000_000; ++i)
            {
                progress.Add(1);
            }

            Assert.AreEqual(1000, told.Count);
            Assert.AreEqual(1_000L, told[0]);
            Assert.AreEqual(1_000_000L, told[^1]);
            Assert.AreEqual(1_000_000L, progress.BytesDone);
        }

        [TestMethod]
        public void Add_ReadsLargerThanAStep_TellsOnceEachRead()
        {
            List<long> told = new();
            ByteProgress progress = new(1_000, told.Add);

            progress.Add(400);
            progress.Add(400);
            progress.Add(200);

            CollectionAssert.AreEqual(new[] { 400L, 800L, 1_000L }, told);
        }

        [TestMethod]
        public void Add_SizeNotKnown_TellsEverySixteenMebibytes()
        {
            List<long> told = new();
            ByteProgress progress = new(null, told.Add);

            for(int i = 0; i < 40; ++i)
            {
                progress.Add(1024 * 1024);
            }

            CollectionAssert.AreEqual(new[] { 16L * 1024 * 1024, 32L * 1024 * 1024 }, told);
        }

        [TestMethod]
        public void Add_ReadsOnSeveralThreads_CountsEveryByteAndTellsEachStepOnce()
        {
            int told = 0;
            ByteProgress progress = new(8_000_000, _ => System.Threading.Interlocked.Increment(ref told));

            Parallel.For(0, 8, new ParallelOptions { MaxDegreeOfParallelism = 8 }, thread =>
            {
                for(int i = 0; i < 1_000_000; ++i)
                {
                    progress.Add(1);
                }
            });

            Assert.AreEqual(8_000_000L, progress.BytesDone);
            Assert.IsTrue(told <= 1000, Invariant($"told {told} times"));
            Assert.IsTrue(told >= 900, Invariant($"told only {told} times"));
        }

        [TestMethod]
        public void Remaining_AQuarterDone_ProjectsThreeTimesTheTimeSoFar()
        {
            Assert.AreEqual(TimeSpan.FromMinutes(30), ProgressMath.Remaining(TimeSpan.FromMinutes(10), 250, 1_000));
            Assert.AreEqual(25.0, ProgressMath.Percent(250, 1_000));
        }

        [TestMethod]
        public void Remaining_NothingDone_IsNotKnown()
        {
            Assert.IsNull(ProgressMath.Remaining(TimeSpan.FromMinutes(10), 0, 1_000));
            Assert.AreEqual(0.0, ProgressMath.Percent(0, 0));
        }

        [TestMethod]
        public void Remaining_MoreDoneThanPlanned_NeverNegative()
        {
            Assert.AreEqual(TimeSpan.Zero, ProgressMath.Remaining(TimeSpan.FromMinutes(10), 1_500, 1_000));
            Assert.AreEqual(100.0, ProgressMath.Percent(1_500, 1_000));
        }

        [TestMethod]
        public void ReportIgnoringErrors_HandlerThatThrows_IsIgnored()
        {
            FakeProgress<int> progress = new()
            {
                Failure = new InvalidOperationException("The progress handler failed."),
            };

            ProgressMath.ReportIgnoringErrors(progress, 1);
            ProgressMath.ReportIgnoringErrors<int>(null, 2);

            CollectionAssert.AreEqual(new[] { 1 }, new List<int>(progress.Reports));
        }
    }
}
