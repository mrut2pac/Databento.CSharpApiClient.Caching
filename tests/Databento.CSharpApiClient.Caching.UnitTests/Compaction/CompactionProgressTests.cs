using System;
using System.IO;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Compaction;
using Databento.CSharpApiClient.DataModel;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests.Compaction
{
    [TestClass]
    public class CompactionProgressTests
    {
        private const string Group = "SPXW.OPT";

        private const int DayFiles = 42_470;

        private static readonly string Folder = Path.Combine(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, "2022", "02");

        [TestMethod]
        public void DayFiles_IsObsoleteAndForwardsToDayFileCount()
        {
            ArchiveCompactionProgress progress = new(Folder, Group, 17, 1, 3, 0, 0, 51, 0, 1_000, 0, TimeSpan.Zero, null, false);

#pragma warning disable CS0618
            Assert.AreEqual(progress.DayFileCount, progress.DayFiles);
#pragma warning restore CS0618
            Assert.AreEqual(17, progress.DayFileCount);
            Assert.IsTrue(Attribute.IsDefined(typeof(ArchiveCompactionProgress).GetProperty("DayFiles"), typeof(ObsoleteAttribute)));
        }

        [TestMethod]
        public void StartGroup_FirstGroup_IsEstimating()
        {
            CompactionProgress progress = new(3, 1_000, 1_000_000);

            ArchiveCompactionProgress started = progress.StartGroup(Folder, Group, DayFiles, TimeSpan.Zero);

            Assert.AreEqual(Folder, started.RelativeDirectory);
            Assert.AreEqual(Group, started.Group);
            Assert.AreEqual(DayFiles, started.DayFileCount);
            Assert.AreEqual(1, started.GroupNumber);
            Assert.AreEqual(3, started.PlannedGroups);
            Assert.AreEqual(0, started.GroupsFinished);
            Assert.AreEqual(0L, started.DayFilesDone);
            Assert.AreEqual(1_000L, started.PlannedDayFiles);
            Assert.AreEqual(0L, started.BytesDone);
            Assert.AreEqual(1_000_000L, started.PlannedBytes);
            Assert.AreEqual(0.0, started.PercentDone);
            Assert.AreEqual(TimeSpan.Zero, started.Elapsed);
            Assert.IsNull(started.EstimatedRemaining, "nothing is done to estimate by");
        }

        [TestMethod]
        public void StartGroup_HalfTheBytesDone_ProjectsTheRestAtThePaceSoFar()
        {
            CompactionProgress progress = new(3, 1_000, 1_000_000);
            progress.StartGroup(Folder, Group, DayFiles, TimeSpan.Zero);
            progress.EndGroup(Folder, Group, 10, 500_000, 1, TimeSpan.FromMinutes(10));

            ArchiveCompactionProgress started = progress.StartGroup(Folder, Group, DayFiles, TimeSpan.FromMinutes(10));

            Assert.AreEqual(2, started.GroupNumber);
            Assert.AreEqual(1, started.GroupsFinished);
            Assert.AreEqual(10L, started.DayFilesDone);
            Assert.AreEqual(500_000L, started.BytesDone);
            Assert.AreEqual(50.0, started.PercentDone, "by bytes, though 1% of the day files are done");
            Assert.AreEqual(TimeSpan.FromMinutes(10), started.Elapsed);
            Assert.AreEqual(TimeSpan.FromMinutes(10), started.EstimatedRemaining);
        }

        [TestMethod]
        public void StartGroup_ATenthOfTheBytesDone_ProjectsNineTimesTheTimeSoFar()
        {
            CompactionProgress progress = new(2, 1_000, 1_000_000);
            progress.StartGroup(Folder, Group, DayFiles, TimeSpan.Zero);
            progress.EndGroup(Folder, Group, 900, 100_000, 1, TimeSpan.FromHours(1));

            ArchiveCompactionProgress started = progress.StartGroup(Folder, Group, DayFiles, TimeSpan.FromHours(1));

            Assert.AreEqual(10.0, started.PercentDone, "by bytes, though 90% of the day files are done");
            Assert.AreEqual(TimeSpan.FromHours(9), started.EstimatedRemaining);
        }

        [TestMethod]
        public void StartGroup_NoDayFilesPlanned_GoesByBytes()
        {
            // a conversion or a rebuild of a cache with no day files reads only archive files
            CompactionProgress progress = new(4, 0, 4_000);
            progress.StartGroup(Folder, Group, 0, TimeSpan.Zero);
            progress.EndGroup(Folder, Group, 0, 1_000, 1, TimeSpan.FromMinutes(10));

            ArchiveCompactionProgress started = progress.StartGroup(Folder, Group, 0, TimeSpan.FromMinutes(10));

            Assert.AreEqual(25.0, started.PercentDone);
            Assert.AreEqual(TimeSpan.FromMinutes(30), started.EstimatedRemaining, "a quarter in 10 minutes, three quarters left");
        }

        [TestMethod]
        public void StartGroup_FinishedGroupThatReadNothing_IsStillEstimating()
        {
            // a group only cleaned reads nothing, which says nothing of the pace
            CompactionProgress progress = new(2, 1_000, 1_000_000);
            progress.StartGroup(Folder, Group, DayFiles, TimeSpan.Zero);
            progress.EndGroup(Folder, Group, 0, 0, 1, TimeSpan.FromMinutes(1));

            ArchiveCompactionProgress started = progress.StartGroup(Folder, Group, DayFiles, TimeSpan.FromMinutes(1));

            Assert.AreEqual(1, started.GroupsFinished);
            Assert.AreEqual(0.0, started.PercentDone);
            Assert.IsNull(started.EstimatedRemaining);
        }

        [TestMethod]
        public void StartGroup_MoreWorkThanPlanned_GoesByGroupsAndNeverShowsANegativeWait()
        {
            // day files saved while the run goes on make the month folders hold more than the planning pass counted
            CompactionProgress progress = new(1, 100, 1_000);
            progress.StartGroup(Folder, Group, DayFiles, TimeSpan.Zero);
            progress.EndGroup(Folder, Group, 150, 1_500, 1, TimeSpan.FromMinutes(1));

            ArchiveCompactionProgress started = progress.StartGroup(Folder, Group, DayFiles, TimeSpan.FromMinutes(1));

            Assert.AreEqual(2, started.GroupNumber);
            Assert.AreEqual(2, started.PlannedGroups, "the groups started outgrow the plan");
            Assert.AreEqual(150L, started.DayFilesDone);
            Assert.AreEqual(1_500L, started.BytesDone);
            Assert.AreEqual(50.0, started.PercentDone, "one group of the two started; the group starting is not done");
            Assert.AreEqual(TimeSpan.FromMinutes(1), started.EstimatedRemaining, "one group left at a minute a group");
        }

        [TestMethod]
        public void StartGroup_NoBytesPlanned_GoesByGroups()
        {
            // groups only cleaned read nothing
            CompactionProgress progress = new(4, 0, 0);
            progress.StartGroup(Folder, Group, 0, TimeSpan.Zero);
            progress.EndGroup(Folder, Group, 0, 0, 1, TimeSpan.FromMinutes(10));

            ArchiveCompactionProgress started = progress.StartGroup(Folder, Group, 0, TimeSpan.FromMinutes(10));

            Assert.AreEqual(25.0, started.PercentDone);
            Assert.AreEqual(TimeSpan.FromMinutes(30), started.EstimatedRemaining);
        }

        [TestMethod]
        public void EndGroup_WhileTheOtherGroupsRun_TellsTheBytesDone()
        {
            // every group starts at once when the run has fewer than MaxParallelGroups, so only their ends move the bar
            CompactionProgress progress = new(3, 300, 3_000);
            for(int i = 0; i < 3; ++i)
            {
                Assert.AreEqual(0.0, progress.StartGroup(Folder, Group, 100, TimeSpan.Zero).PercentDone);
            }

            ArchiveCompactionProgress ended = progress.EndGroup(Folder, Group, 100, 1_000, 2, TimeSpan.FromMinutes(5));

            Assert.IsTrue(ended.GroupEnded);
            Assert.AreEqual(2, ended.GroupNumber, "the group's own number, as its start told it");
            Assert.AreEqual(1, ended.GroupsFinished);
            Assert.AreEqual(100L, ended.DayFilesDone);
            Assert.AreEqual(1_000L, ended.BytesDone);
            Assert.AreEqual(100.0 / 3, ended.PercentDone, 1e-9);
            Assert.AreEqual(TimeSpan.FromMinutes(10), ended.EstimatedRemaining, "two thirds left at the pace of the first");
        }

        [TestMethod]
        public void EndGroup_LastGroup_IsAHundredWithNothingLeft()
        {
            CompactionProgress progress = new(2, 2, 2_000);
            progress.StartGroup(Folder, Group, 1, TimeSpan.Zero);
            progress.StartGroup(Folder, Group, 1, TimeSpan.Zero);
            progress.EndGroup(Folder, Group, 1, 1_000, 1, TimeSpan.FromMinutes(1));

            ArchiveCompactionProgress last = progress.EndGroup(Folder, Group, 1, 1_000, 2, TimeSpan.FromMinutes(2));

            Assert.AreEqual(100.0, last.PercentDone);
            Assert.AreEqual(TimeSpan.Zero, last.EstimatedRemaining);
        }

        [TestMethod]
        public void StartGroup_NothingPlanned_StillCounts()
        {
            CompactionProgress progress = new(0, 0, 0);

            ArchiveCompactionProgress started = progress.StartGroup(Folder, Group, DayFiles, TimeSpan.Zero);

            Assert.AreEqual(1, started.GroupNumber);
            Assert.AreEqual(1, started.PlannedGroups);
            Assert.AreEqual(0.0, started.PercentDone);
            Assert.IsNull(started.EstimatedRemaining);
        }

        [TestMethod]
        public void StartGroup_GroupsCompactedAtOnce_CountsEveryGroupDayFileAndByte()
        {
            // 8 threads each compact 100,000 groups one after another, as MaxParallelGroups 8 does
            CompactionProgress progress = new(800_001, 1_600_000, 3_200_000);

            Parallel.For(0, 8, new ParallelOptions { MaxDegreeOfParallelism = 8 }, thread =>
            {
                for(int group = 0; group < 100_000; ++group)
                {
                    int number = progress.StartGroup(Folder, Group, 1, TimeSpan.FromMinutes(10), 2).GroupNumber;
                    progress.EndGroup(Folder, Group, 1, 2, number, TimeSpan.FromMinutes(10));
                }
            });

            ArchiveCompactionProgress started = progress.StartGroup(Folder, Group, DayFiles, TimeSpan.FromMinutes(10));

            Assert.AreEqual(800_001, started.GroupNumber);
            Assert.AreEqual(800_000, started.GroupsFinished);
            Assert.AreEqual(800_000L, started.DayFilesDone);
            Assert.AreEqual(1_600_000L, started.BytesDone);
            Assert.AreEqual(50.0, started.PercentDone);
            Assert.AreEqual(TimeSpan.FromMinutes(10), started.EstimatedRemaining);
        }
    }
}
