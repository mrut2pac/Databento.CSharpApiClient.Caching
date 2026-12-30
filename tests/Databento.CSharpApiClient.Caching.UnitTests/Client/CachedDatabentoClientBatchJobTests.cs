// Ignore Spelling: Cbbo dbn zstd

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.Exceptions;

using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using static Databento.CSharpApiClient.Caching.UnitTests.Client.CachedClientFixture;

namespace Databento.CSharpApiClient.Caching.UnitTests.Client
{
    /// <summary>
    /// <see cref="CachedDatabentoClient.RunBatchJobAsync"/> against the fake's batch jobs, whose files are a sample folder with invented market values:
    /// the 2026-10-16 SPXW 6600 call and put over 2026-10-15 and 10-16, DBN, zstd, split by day
    /// </summary>
    [TestClass]
    public sealed class CachedDatabentoClientBatchJobTests
    {
        private static readonly DateTime First = Day.AddDays(-1);

        private static readonly DateTimeOffset RangeStart = new(First);

        private static readonly DateTimeOffset RangeEnd = DayEnd;

        [TestMethod]
        public async Task RunBatchJobAsync_Progress_TellsEachPollThenTheDownloadThenTheSaving()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                FakeProgress<BatchProgress> progress = new();

                BatchReport report = await client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call, Put }, RangeStart, RangeEnd, 1m, progress);

                Assert.AreEqual(4, report.SymbolDaysSaved);
                IReadOnlyList<BatchProgress> reports = progress.Reports;
                string jobId = fixture.Databento.Jobs.Single().Id;
                Assert.IsTrue(reports.All(told => told.JobId == jobId && told.JobNumber == 1 && told.JobCount == 1), "every step is the one job's");
                CollectionAssert.AreEqual(reports.Select(told => told.Phase).Order().ToArray(), reports.Select(told => told.Phase).ToArray(), "the steps in order");
                Assert.AreEqual(3, reports.Count(told => told.Phase == BatchPhase.WaitingForJob), "queued, processing, done: one report a poll");
                CollectionAssert.AreEqual(
                    new[] { 0.0, 50.0, 100.0 },
                    reports.Where(told => told.Phase == BatchPhase.WaitingForJob).Select(told => told.PercentDone).ToArray(),
                    "Databento's own percent; none while queued, told as 0");

                BatchProgress downloaded = reports.Last(told => told.Phase == BatchPhase.DownloadingFiles);
                Assert.IsTrue(downloaded.FileCount > 0);
                Assert.AreEqual(downloaded.FileCount, downloaded.FilesDone);
                Assert.IsTrue(downloaded.PlannedBytes > 0, "the sizes Databento lists");
                Assert.AreEqual(downloaded.PlannedBytes, downloaded.BytesDone);
                Assert.AreEqual(100.0, downloaded.PercentDone);
                Assert.AreEqual(0, reports.First(told => told.Phase == BatchPhase.DownloadingFiles).FilesDone);

                BatchProgress saved = reports[^1];
                Assert.AreEqual(BatchPhase.SavingDayFiles, saved.Phase);
                Assert.AreEqual(saved.FileCount, saved.FilesDone);
                Assert.AreEqual(100.0, saved.PercentDone);
            }
        }

        [TestMethod]
        public async Task RunBatchJobAsync_ProgressThatThrows_StillSavesTheJob()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                FakeProgress<BatchProgress> progress = new()
                {
                    Failure = new InvalidOperationException("The progress handler failed."),
                };

                BatchReport report = await client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call, Put }, RangeStart, RangeEnd, 1m, progress);

                Assert.AreEqual(4, report.SymbolDaysSaved);
                Assert.IsTrue(progress.Reports.Count > 3);
            }
        }

        [TestMethod]
        public async Task RunBatchJobAsync_NothingCached_SubmitsOneDbnJobOfTheWholeDaysAndSavesItsFiles()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                BatchReport report = await client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call, Put }, RangeStart.AddHours(14), RangeEnd.AddHours(-3), 1m);

                FakeBatchJob job = fixture.Databento.Jobs.Single();
                CollectionAssert.AreEqual(new[] { Call, Put }, job.Symbols);
                Assert.AreEqual("cbbo-1m", job.Fields["schema"]);
                Assert.AreEqual(RangeStart, ParseTime(job.Fields["start"]));
                Assert.AreEqual(RangeEnd, ParseTime(job.Fields["end"]));
                Assert.AreEqual("dbn", job.Fields["encoding"]);
                Assert.AreEqual("zstd", job.Fields["compression"]);
                Assert.AreEqual("day", job.Fields["split_duration"]);
                Assert.AreEqual("true", job.Fields["split_symbols"]);
                CollectionAssert.AreEqual(new[] { job.Id }, report.JobIds.ToArray());
                Assert.AreEqual(0, report.ReusedJobIds.Count);
                Assert.AreEqual(0.000235m, report.CostUsd);
                Assert.AreEqual(4, report.SymbolDaysSaved);
                Assert.AreEqual(429, fixture.ReadCbboDayFile(Call, First).Length);
                Assert.AreEqual(331, fixture.ReadCbboDayFile(Put, Day).Length);
            }
        }

        [TestMethod]
        public async Task RunBatchJobAsync_JobQueuedThenProcessing_AsksForItsStateAtThePollInterval()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient(options => options.BatchPollInterval = TimeSpan.FromSeconds(7)))
            {
                await client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call, Put }, RangeStart, RangeEnd, 1m);

                CollectionAssert.AreEqual(new[] { TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(7) }, fixture.Clock.Waits.ToArray());
            }
        }

        [TestMethod]
        public async Task RunBatchJobAsync_JobWaitedFor_LogsItsStateOnceAMinuteAndWhenItChanges()
        {
            FakeLogger logger = new();
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient(options =>
            {
                options.Logger = logger;
                options.BatchPollInterval = TimeSpan.FromSeconds(30);
            }))
            {
                fixture.Databento.JobStates = new[] { "queued", "queued", "queued", "queued", "processing", "processing", "processing", "done" };

                await client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call, Put }, RangeStart, RangeEnd, 1m);

                string jobId = fixture.Databento.Jobs.Single().Id;
                CollectionAssert.AreEqual(
                    new[]
                    {
                        Invariant($"Batch job {jobId} is queued at Databento, waited 00:00:00"),
                        Invariant($"Batch job {jobId} is queued at Databento, waited 00:01:00"),
                        Invariant($"Batch job {jobId} is processing at Databento (50%), waited 00:02:00"),
                        Invariant($"Batch job {jobId} is processing at Databento (50%), waited 00:03:00"),
                    },
                    logger.Find(LogLevel.Information, " at Databento").Select(entry => entry.Message).ToArray());
            }
        }

        [TestMethod]
        public async Task RunBatchJobAsync_JobStateChangesWithinTheMinute_IsLoggedAtOnce()
        {
            FakeLogger logger = new();
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient(options =>
            {
                options.Logger = logger;
                options.BatchPollInterval = TimeSpan.FromSeconds(30.5);
            }))
            {
                fixture.Databento.JobStates = new[] { "queued", "processing", "processing", "processing", "done" };

                await client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call, Put }, RangeStart, RangeEnd, 1m);

                string[] waits = logger.Find(LogLevel.Information, " at Databento").Select(entry => entry.Message[^8..]).ToArray();
                CollectionAssert.AreEqual(new[] { "00:00:00", "00:00:30", "00:01:31" }, waits, "the minute is counted from the last line, and the time waited is in whole seconds");
                Assert.AreEqual(2012, logger.Find(LogLevel.Information, " at Databento")[0].EventId.Id);
            }
        }

        [TestMethod]
        public async Task RunBatchJobAsync_JobDoneAtTheFirstPoll_LogsNoWait()
        {
            FakeLogger logger = new();
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient(options => options.Logger = logger))
            {
                fixture.Databento.JobStates = new[] { "done" };

                await client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call, Put }, RangeStart, RangeEnd, 1m);

                logger.AssertNotLogged(" at Databento");
            }
        }

        [TestMethod]
        public async Task RunBatchJobAsync_SomeSymbolDaysCached_AsksOnlyForTheSymbolsMissingThem()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                fixture.Cache.SaveDayFile(CacheFixture.Opra, CacheFixture.Cbbo, Call, First, Cbbo(Call, First, 1));
                fixture.Cache.SaveDayFile(CacheFixture.Opra, CacheFixture.Cbbo, Call, Day, Cbbo(Call, Day, 1));

                BatchReport report = await client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call, Put }, RangeStart, RangeEnd, 1m);

                CollectionAssert.AreEqual(new[] { Put }, fixture.Databento.Jobs.Single().Symbols);
                Assert.AreEqual(1, fixture.ReadCbboDayFile(Call, First).Length);
                Assert.AreEqual(2, report.SymbolDaysSaved);
                Assert.AreEqual(4, report.SymbolDaysAlreadyCached);
            }
        }

        [TestMethod]
        public async Task RunBatchJobAsync_EverythingCached_SubmitsNothingAndPricesNothing()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                foreach(string symbol in new[] { Call, Put })
                {
                    foreach(DateTime day in new[] { First, Day })
                    {
                        fixture.Cache.SaveDayFile(CacheFixture.Opra, CacheFixture.Cbbo, symbol, day, Cbbo(symbol, day, 1));
                    }
                }

                BatchReport report = await client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call, Put }, RangeStart, RangeEnd, 1m);

                Assert.AreEqual(0, fixture.Databento.Jobs.Count);
                Assert.AreEqual(0, fixture.Databento.RequestsTo("metadata.get_cost").Count);
                Assert.AreEqual(4, report.SymbolDaysAlreadyCached);
                Assert.AreEqual(0, report.JobIds.Count);
            }
        }

        [TestMethod]
        public async Task RunBatchJobAsync_PricedAboveTheCeiling_ThrowsAndSubmitsNothing()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                fixture.Databento.Cost = 7.40m;

                BatchJobTooExpensiveException thrown = await Assert.ThrowsExceptionAsync<BatchJobTooExpensiveException>(
                    () => client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call, Put }, RangeStart, RangeEnd, 5m));

                Assert.AreEqual(7.40m, thrown.EstimatedCostUsd);
                Assert.AreEqual(5m, thrown.MaxCostUsd);
                Assert.AreEqual(0, fixture.Databento.Jobs.Count);
            }
        }

        [TestMethod]
        [DataRow("7.4", DisplayName = "a price no double holds exactly")]
        [DataRow("0.00000235", DisplayName = "a price a double writes with an exponent")]
        public async Task RunBatchJobAsync_PricedAtTheCeiling_IsSubmitted(string price)
        {
            decimal ceiling = decimal.Parse(price, CultureInfo.InvariantCulture);
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                fixture.Databento.Cost = ceiling;

                await client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call, Put }, RangeStart, RangeEnd, ceiling);

                Assert.AreEqual(1, fixture.Databento.Jobs.Count);
            }
        }

        [TestMethod]
        public async Task RunBatchJobAsync_SameQuerySubmittedBefore_DownloadsThatJobAgainWithoutPaying()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                fixture.Databento.Jobs.Add(EarlierJob("EARLIER-1", fixture.Clock.GetUtcNow().UtcDateTime.AddDays(20)));

                BatchReport report = await client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Put, Call }, RangeStart, RangeEnd, 1m);

                Assert.AreEqual(1, fixture.Databento.Jobs.Count);
                Assert.AreEqual(0, fixture.Databento.RequestsTo("metadata.get_cost").Count);
                CollectionAssert.AreEqual(new[] { "EARLIER-1" }, report.ReusedJobIds.ToArray());
                Assert.AreEqual(0, report.JobIds.Count);
                Assert.AreEqual(0m, report.CostUsd);
                Assert.AreEqual(4, report.SymbolDaysSaved);
            }
        }

        [TestMethod]
        public async Task RunBatchJobAsync_JobSubmittedBeforeExpiresWithinTheHour_IsNotReused()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                fixture.Databento.Jobs.Add(EarlierJob("EARLIER-1", fixture.Clock.GetUtcNow().UtcDateTime.AddMinutes(30)));

                BatchReport report = await client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call, Put }, RangeStart, RangeEnd, 1m);

                Assert.AreEqual(2, fixture.Databento.Jobs.Count);
                Assert.AreEqual(0, report.ReusedJobIds.Count);
                Assert.AreEqual(1, report.JobIds.Count);
            }
        }

        [TestMethod]
        public async Task RunBatchJobAsync_JobSubmittedBeforeNotCoveringTheQuery_IsNotReused()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                DateTime expires = fixture.Clock.GetUtcNow().UtcDateTime.AddDays(20);
                FakeBatchJob otherSchema = EarlierJob("EARLIER-TCBBO", expires);
                otherSchema.Fields["schema"] = "tcbbo";
                FakeBatchJob shorter = EarlierJob("EARLIER-SHORTER", expires);
                shorter.Fields["end"] = "2026-10-16T00:00:00Z";
                FakeBatchJob fewerSymbols = EarlierJob("EARLIER-CALL", expires);
                fewerSymbols.Fields["symbols"] = Call;
                FakeBatchJob csv = EarlierJob("EARLIER-CSV", expires);
                csv.Fields["encoding"] = "csv";
                fixture.Databento.Jobs.AddRange(new[] { otherSchema, shorter, fewerSymbols, csv });

                BatchReport report = await client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call, Put }, RangeStart, RangeEnd, 1m);

                Assert.AreEqual(0, report.ReusedJobIds.Count);
                Assert.AreEqual(1, report.JobIds.Count);
            }
        }

        [TestMethod]
        public async Task RunBatchJobAsync_JobSubmittedBeforeCoveringMore_IsReused()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                FakeBatchJob wider = EarlierJob("EARLIER-WIDER", fixture.Clock.GetUtcNow().UtcDateTime.AddDays(20));
                wider.Fields["start"] = "2026-10-01T00:00:00Z";
                wider.Fields["end"] = "2026-10-20T00:00:00Z";
                wider.Fields["symbols"] = Put + ",SPXW  261016C06700000," + Call;
                wider.Fields["encoding"] = "json";
                wider.Fields["split_symbols"] = "true";
                fixture.Databento.Jobs.Add(wider);

                BatchReport report = await client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call, Put }, RangeStart, RangeEnd, 1m);

                CollectionAssert.AreEqual(new[] { "EARLIER-WIDER" }, report.ReusedJobIds.ToArray());
                Assert.AreEqual(1, fixture.Databento.Jobs.Count);
            }
        }

        [TestMethod]
        public async Task RunBatchJobAsync_CachedDayBetweenMissingOnes_AsksForEachRunApart()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                fixture.Cache.SaveDayFile(CacheFixture.Opra, CacheFixture.Cbbo, Call, First, Cbbo(Call, First, 1));
                fixture.Cache.SaveDayFile(CacheFixture.Opra, CacheFixture.Cbbo, Put, First, Cbbo(Put, First, 1));

                await client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call, Put }, RangeStart.AddDays(-1), RangeEnd, 1m);

                CollectionAssert.AreEqual(new[] { RangeStart.AddDays(-1), RangeStart.AddDays(1) }, fixture.Databento.Jobs.Select(job => ParseTime(job.Fields["start"])).ToArray());
                CollectionAssert.AreEqual(new[] { RangeStart, RangeEnd }, fixture.Databento.Jobs.Select(job => ParseTime(job.Fields["end"])).ToArray());
            }
        }

        [TestMethod]
        public async Task RunBatchJobAsync_SymbolsInAnyOrder_AreChunkedInOrdinalOrder()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient(options => options.MaxSymbolsPerRequest = 1))
            {
                await client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Put, Call }, RangeStart, RangeEnd, 1m);

                CollectionAssert.AreEqual(new[] { Call, Put }, fixture.Databento.Jobs.SelectMany(job => job.Symbols).ToArray());
            }
        }

        [TestMethod]
        public async Task RunBatchJobAsync_ArchiveFileUnreadable_ThrowsRatherThanBuyingItsMonth()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                string archive = fixture.Cache.WriteCbboFile(
                    new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc),
                    0,
                    new Caching.Archive.ArchiveSymbolDay<DataModel.ICbboRecord>(Call, First, new DataModel.ICbboRecord[] { Cbbo(Call, First, 1) }));
                File.WriteAllBytes(archive, new byte[] { 1, 2, 3 });

                await Assert.ThrowsExceptionAsync<InvalidDataException>(() => client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call, Put }, RangeStart, RangeEnd, 1m));

                Assert.AreEqual(0, fixture.Databento.Jobs.Count);
            }
        }

        [TestMethod]
        public async Task RunBatchJobAsync_OneJobFails_TheOthersAreStillSaved()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient(options => options.MaxSymbolsPerRequest = 1))
            {
                fixture.Databento.WrongHashes.Add("opra-pillar-20261016.cbbo-1m.dbn.zst");
                fixture.Databento.WrongHashJob = "TEST-1";

                await Assert.ThrowsExceptionAsync<InvalidDataException>(() => client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call, Put }, RangeStart, RangeEnd, 1m));

                Assert.AreEqual(2, fixture.Databento.Jobs.Count);
                Assert.AreEqual(331, fixture.ReadCbboDayFile(Put, Day).Length);
            }
        }

        [TestMethod]
        public async Task RunBatchJobAsync_DownloadFolderGiven_DownloadsThereAndClearsIt()
        {
            using(CachedClientFixture fixture = new())
            {
                string downloads = Path.Combine(fixture.Cache.Folder, "Downloads");
                using(CachedDatabentoClient client = fixture.CreateClient(options => options.BatchDownloadFolder = downloads))
                {
                    BatchReport report = await client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call, Put }, RangeStart, RangeEnd, 1m);

                    Assert.AreEqual(4, report.SymbolDaysSaved);
                    Assert.IsTrue(Directory.Exists(downloads));
                    Assert.AreEqual(0, Directory.GetFileSystemEntries(downloads).Length);
                }
            }
        }

        [TestMethod]
        public async Task RunBatchJobAsync_DayNotFinal_IsLeftOutOfTheJob()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                fixture.Databento.Conditions[Day] = "pending";

                BatchReport report = await client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call, Put }, RangeStart, RangeEnd, 1m);

                Assert.AreEqual(DayStart, ParseTime(fixture.Databento.Jobs.Single().Fields["end"]));
                CollectionAssert.AreEqual(new[] { Day }, report.DaysLeftOut.ToArray());
            }
        }

        [TestMethod]
        public async Task RunBatchJobAsync_NoDayFinal_SubmitsNothing()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                fixture.Databento.AvailableEndUtc = First;

                BatchReport report = await client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call, Put }, RangeStart, RangeEnd, 1m);

                Assert.AreEqual(0, fixture.Databento.Jobs.Count);
                CollectionAssert.AreEqual(new[] { First, Day }, report.DaysLeftOut.ToArray());
            }
        }

        [TestMethod]
        public async Task RunBatchJobAsync_JobExpires_Throws()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                fixture.Databento.JobStates = new[] { "queued", "expired" };

                await Assert.ThrowsExceptionAsync<InvalidOperationException>(
                    () => client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call, Put }, RangeStart, RangeEnd, 1m));

                Assert.IsNull(fixture.ReadCbboDayFile(Call, First));
            }
        }

        [TestMethod]
        public async Task RunBatchJobAsync_FileNotMatchingItsHash_ThrowsAndSavesNothing()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                fixture.Databento.WrongHashes.Add("opra-pillar-20261016.cbbo-1m.dbn.zst");

                await Assert.ThrowsExceptionAsync<InvalidDataException>(() => client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call, Put }, RangeStart, RangeEnd, 1m));

                Assert.IsNull(fixture.ReadCbboDayFile(Call, First));
            }
        }

        [DataTestMethod]
        [DataRow("dropped")]
        [DataRow("cut short")]
        [DataRow("timed out")]
        [DataRow("stalled")]
        public async Task RunBatchJobAsync_SubmissionAnswerLost_FindsTheJobAndDoesNotSubmitItAgain(string cause)
        {
            Exception lostAnswer = cause switch
            {
                "dropped" => new HttpRequestException(cause),
                "cut short" => new IOException(cause),
                "timed out" => new TaskCanceledException(cause, new TimeoutException()),
                _ => new TimeoutException(cause),
            };
            FakeLogger logger = new();
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient(options => options.Logger = logger))
            {
                fixture.Databento.LostSubmitAnswers.Enqueue(lostAnswer);

                BatchReport report = await client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call, Put }, RangeStart, RangeEnd, 1m);

                FakeBatchJob job = fixture.Databento.Jobs.Single();
                Assert.AreEqual(4, report.SymbolDaysSaved);
                CollectionAssert.AreEqual(new[] { job.Id }, report.JobIds.ToArray(), "the job is this call's own");
                Assert.AreEqual(0, report.ReusedJobIds.Count);
                Assert.AreEqual(job.CostUsd, report.CostUsd);
                Assert.AreEqual(TimeSpan.FromSeconds(10), fixture.Clock.Waits[0], "the job is given time to be listed");
                Assert.AreEqual(2013, logger.Find(LogLevel.Warning, "got no answer").Single().EventId.Id);
                Assert.AreEqual(2014, logger.Find(LogLevel.Information, "was created all the same").Single().EventId.Id);
            }
        }

        [TestMethod]
        public async Task RunBatchJobAsync_SubmissionNeverArrived_IsSubmittedAgain()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                FailSubmissions(fixture, 1, () => new HttpRequestException("dropped"));

                BatchReport report = await client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call, Put }, RangeStart, RangeEnd, 1m);

                Assert.AreEqual(4, report.SymbolDaysSaved);
                Assert.AreEqual(2, fixture.Databento.RequestsTo("batch.submit_job").Count);
                Assert.AreEqual(1, fixture.Databento.Jobs.Count);
                CollectionAssert.AreEqual(Enumerable.Repeat(TimeSpan.FromSeconds(10), 6).ToArray(), fixture.Clock.Waits.Take(6).ToArray(), "looked for during a minute first");
            }
        }

        [TestMethod]
        public async Task RunBatchJobAsync_JobListedWithinTheMinute_IsNotSubmittedAgain()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                fixture.Databento.LostSubmitAnswers.Enqueue(new HttpRequestException("dropped"));
                int listings = 0;
                fixture.Databento.Respond = request => request.EndpointPath == "batch.list_jobs" && fixture.Databento.Jobs.Count > 0 && ++listings < 6
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") }
                    : null;

                BatchReport report = await client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call, Put }, RangeStart, RangeEnd, 1m);

                Assert.AreEqual(4, report.SymbolDaysSaved);
                Assert.AreEqual(6, listings);
                Assert.AreEqual(1, fixture.Databento.RequestsTo("batch.submit_job").Count);
            }
        }

        [TestMethod]
        public async Task RunBatchJobAsync_LastSubmissionAnswerLost_StillFindsTheJob()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                FailSubmissions(fixture, 2, () => new HttpRequestException("dropped"));
                fixture.Databento.LostSubmitAnswers.Enqueue(new HttpRequestException("dropped"));

                BatchReport report = await client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call, Put }, RangeStart, RangeEnd, 1m);

                Assert.AreEqual(4, report.SymbolDaysSaved);
                Assert.AreEqual(3, fixture.Databento.RequestsTo("batch.submit_job").Count);
            }
        }

        [TestMethod]
        public async Task RunBatchJobAsync_NoSubmissionArrives_ThrowsTheErrorAfterThreeAttempts()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                HttpRequestException dropped = new("dropped");
                FailSubmissions(fixture, int.MaxValue, () => dropped);

                HttpRequestException error = await Assert.ThrowsExceptionAsync<HttpRequestException>(
                    () => client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call, Put }, RangeStart, RangeEnd, 1m));

                Assert.AreSame(dropped, error);
                Assert.AreEqual(3, fixture.Databento.RequestsTo("batch.submit_job").Count);
            }
        }

        [DataTestMethod]
        [DataRow(5, DisplayName = "Back at the last listing")]
        [DataRow(int.MaxValue, DisplayName = "Not back")]
        public async Task RunBatchJobAsync_JobsCannotBeListedAfterALostAnswer_SubmitsNothingAgain(int failedListings)
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                HttpRequestException dropped = new("dropped");
                fixture.Databento.LostSubmitAnswers.Enqueue(dropped);
                int failed = 0;
                fixture.Databento.Respond = request => request.EndpointPath == "batch.list_jobs" && fixture.Databento.Jobs.Count > 0 && failed++ < failedListings
                    ? throw new TaskCanceledException("timed out", new TimeoutException())
                    : null;

                Task<BatchReport> run = client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call, Put }, RangeStart, RangeEnd, 1m);

                if(failedListings == 5)
                {
                    Assert.AreEqual(4, (await run).SymbolDaysSaved);
                }
                else
                {
                    IOException error = await Assert.ThrowsExceptionAsync<IOException>(() => run);
                    StringAssert.Contains(error.Message, "not known whether the submission reached Databento");
                    Assert.AreSame(dropped, error.InnerException);
                    Assert.AreEqual(6, failed);
                }

                Assert.AreEqual(1, fixture.Databento.RequestsTo("batch.submit_job").Count);
            }
        }

        [DataTestMethod]
        [DataRow(HttpStatusCode.UnprocessableEntity)]
        [DataRow(HttpStatusCode.InternalServerError)]
        public async Task RunBatchJobAsync_SubmissionRefused_IsNotSubmittedAgain(HttpStatusCode status)
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                fixture.Databento.Respond = request => request.EndpointPath == "batch.submit_job" ? FakeDatabento.Error(status, "refused") : null;

                await Assert.ThrowsExceptionAsync<DatabentoHttpException>(
                    () => client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call, Put }, RangeStart, RangeEnd, 1m));

                Assert.AreEqual(1, fixture.Databento.RequestsTo("batch.submit_job").Count);
            }
        }

        [TestMethod]
        public async Task RunBatchJobAsync_CanceledWhileSubmitting_StopsAtOnce()
        {
            using(CancellationTokenSource cancellation = new())
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                FailSubmissions(fixture, int.MaxValue, () =>
                {
                    cancellation.Cancel();
                    return new TaskCanceledException("canceled", null, cancellation.Token);
                });

                await Assert.ThrowsExceptionAsync<TaskCanceledException>(
                    () => client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call, Put }, RangeStart, RangeEnd, 1m, cancellation.Token));

                Assert.AreEqual(1, fixture.Databento.RequestsTo("batch.submit_job").Count);
                Assert.AreEqual(0, fixture.Clock.Waits.Count);
            }
        }

        [TestMethod]
        public void RunBatchJob_Sync_SavesWhatTheAsyncCallSaves()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                BatchReport report = client.RunBatchJob(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call, Put }, RangeStart, RangeEnd, 1m);

                Assert.AreEqual(4, report.SymbolDaysSaved);
            }
        }

        [TestMethod]
        public async Task RunBatchJobAsync_ArgumentsOutOfRange_AreRefusedBeforeAnyRequest()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient client = fixture.CreateClient())
            {
                await Assert.ThrowsExceptionAsync<ArgumentException>(() => client.RunBatchJobAsync(Datasets.OpraPillar, Schema.Definition, new[] { Call }, RangeStart, RangeEnd, 1m));
                await Assert.ThrowsExceptionAsync<ArgumentException>(() => client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { "ALL_SYMBOLS" }, RangeStart, RangeEnd, 1m));
                await Assert.ThrowsExceptionAsync<ArgumentException>(() => client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new string[0], RangeStart, RangeEnd, 1m));
                await Assert.ThrowsExceptionAsync<ArgumentException>(() => client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call }, RangeEnd, RangeEnd, 1m));
                await Assert.ThrowsExceptionAsync<ArgumentOutOfRangeException>(
                    () => client.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, new[] { Call }, RangeStart, RangeEnd, 0m));
                Assert.ThrowsException<ArgumentException>(() => fixture.CreateClient(options => options.BatchPollInterval = TimeSpan.Zero));

                Assert.AreEqual(0, fixture.Databento.RequestsTo("metadata.get_dataset_range").Count + fixture.Databento.Jobs.Count);
            }
        }

        /// <summary>
        /// Makes the first submissions fail before they reach Databento, so none of them creates a job
        /// </summary>
        private static void FailSubmissions(CachedClientFixture fixture, int count, Func<Exception> createError)
        {
            int failed = 0;
            fixture.Databento.Respond = request => request.EndpointPath == "batch.submit_job" && failed++ < count ? throw createError() : null;
        }

        private static FakeBatchJob EarlierJob(string id, DateTime expiresUtc)
        {
            return new FakeBatchJob
            {
                Id = id,
                ExpiresUtc = expiresUtc,
                Fields = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["dataset"] = Datasets.OpraPillar,
                    ["schema"] = Schema.ConsolidatedBBO1Min,
                    ["symbols"] = Call + "," + Put,
                    ["start"] = "2026-10-15T00:00:00Z",
                    ["end"] = "2026-10-17T00:00:00Z",
                    ["encoding"] = "dbn",
                    ["compression"] = "zstd",
                    ["split_duration"] = "day",
                },
            };
        }

        private static DateTimeOffset ParseTime(string value)
        {
            return DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal);
        }
    }
}
