using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.Caching.Logging;
using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Batch;

using Microsoft.Extensions.Logging;

namespace Databento.CSharpApiClient.Caching.Client
{
    /// <summary>
    /// Runs Databento batch jobs for the symbol-days a range lacks and saves their files as day files. Only final days are asked for, each run of consecutive ones apart.
    /// A job submitted before whose symbols and range cover a query, and not expired, is downloaded again rather than paid for twice;
    /// the new jobs are priced first and refused together above the caller's ceiling. Runs on one cache root take turns within the process.
    /// </summary>
    internal sealed class BatchJobs
    {
        private const string Sha256HashPrefix = "sha256:";

        /// <summary>
        /// How many times a job is submitted at most while no answer comes
        /// </summary>
        private const int MaxSubmitAttempts = 3;

        /// <summary>
        /// How many times the account's jobs are listed after a submission without an answer before the job counts as not created: for a minute
        /// </summary>
        private const int MaxCreatedJobChecks = 6;

        /// <summary>
        /// How long past now a job must stay downloadable to be reused, so its files are not withdrawn while they download
        /// </summary>
        private static readonly TimeSpan ReuseMargin = TimeSpan.FromHours(1);

        /// <summary>
        /// How far back the account's jobs are looked through: Databento keeps a job's files about 30 days
        /// </summary>
        private static readonly TimeSpan ReuseLookBack = TimeSpan.FromDays(31);

        /// <summary>
        /// The least time between two log lines of a job waited for while its state stays the same
        /// </summary>
        private static readonly TimeSpan WaitLogInterval = TimeSpan.FromMinutes(1);

        /// <summary>
        /// The wait before each listing of the account's jobs after a submission without an answer
        /// </summary>
        private static readonly TimeSpan CreatedJobCheckInterval = TimeSpan.FromSeconds(10);

        private static readonly string[] LiveStates = { BatchJobStates.Queued, BatchJobStates.Processing, BatchJobStates.Done };

        /// <summary>
        /// One turn per cache root, so two runs never both find nothing to reuse and both pay for the same job
        /// </summary>
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> RootTurns = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The details of jobs found done, which never change again, by job id
        /// </summary>
        private readonly ConcurrentDictionary<string, BatchJob> doneJobs = new(StringComparer.Ordinal);

        private readonly CachedDatabentoClientOptions options;

        private readonly DatabentoHistoricalJsonClient jsonClient;

        private readonly SymbolDayStore store;

        private readonly DatasetAvailability availability;

        private readonly BatchIngestion ingestion;

        private readonly ILogger logger;

        public BatchJobs(CachedDatabentoClientOptions options, DatabentoHistoricalJsonClient jsonClient, SymbolDayStore store, DatasetAvailability availability, BatchIngestion ingestion)
        {
            this.options = options;
            this.jsonClient = jsonClient;
            this.store = store;
            this.availability = availability;
            this.ingestion = ingestion;
            this.logger = options.Logger;
        }

        public async Task<BatchReport> RunBatchJobsAsync(
            string dataset,
            string schemaName,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            decimal maxCostUsd,
            IProgress<BatchProgress> progress,
            CancellationToken cancellationToken)
        {
            NonOwnerRefusals.ThrowIfNotOwner(this.options, nameof(CachedDatabentoClient.RunBatchJobAsync));
            ArgumentException.ThrowIfNullOrEmpty(dataset);
            ArgumentNullException.ThrowIfNull(symbols);
            if(!CachedSchemas.TryGet(schemaName, out ICachedSchema schema))
            {
                throw new ArgumentException(Invariant($"The cache holds no {schemaName}; it holds {string.Join(", ", CachedSchemas.Names)}."), nameof(schemaName));
            }

            RangeChecks.ThrowIfSymbolsCannotBeCached(symbols);
            RangeChecks.ThrowIfEmpty(startUtc, endUtc);

            if(maxCostUsd <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxCostUsd), maxCostUsd, "A batch job needs a cost ceiling above 0.");
            }

            SemaphoreSlim turn = RootTurns.GetOrAdd(Path.TrimEndingDirectorySeparator(Path.GetFullPath(this.options.CacheRoot)), _ => new SemaphoreSlim(1, 1));
            await turn.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await this.RunInTurnAsync(schema, dataset, symbols, startUtc, endUtc, maxCostUsd, progress, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                turn.Release();
            }
        }

        /// <summary>
        /// Saves a batch folder made by any tool as day files
        /// </summary>
        /// <exception cref="InvalidDataException">The folder is not one the cache takes, or holds a schema it does not hold</exception>
        public async Task<BatchReport> IngestFolderAsync(string path, IProgress<BatchProgress> progress, CancellationToken cancellationToken)
        {
            NonOwnerRefusals.ThrowIfNotOwner(this.options, nameof(CachedDatabentoClient.IngestBatchFolderAsync));
            // hashing a folder's files can take minutes, so it runs off the caller's thread
            BatchFolder folder = await Task.Run(() => BatchFolder.Read(path, cancellationToken: cancellationToken), cancellationToken).ConfigureAwait(false);
            if(!CachedSchemas.TryGet(folder.Schema, out ICachedSchema schema))
            {
                throw new InvalidDataException(Invariant($"The batch folder holds {folder.Schema}; the cache holds {string.Join(", ", CachedSchemas.Names)}."));
            }

            BatchProgressTeller teller = new(progress, this.options.Clock, 0);
            teller.StartSaving(folder.DataFiles.Count);
            BatchCounts counts = await schema.IngestAsync(this.ingestion, folder, progress == null ? null : teller.CountFileRead, cancellationToken).ConfigureAwait(false);
            this.logger.BatchFolderIngested(path, counts.Saved, counts.SavedEmpty, counts.AlreadyCached, counts.DaysLeftOut.Count);
            return EmptyReport(counts);
        }

        /// <summary>
        /// Splits a symbol's days into runs of consecutive days
        /// </summary>
        private static IEnumerable<DaySpan> ToDaySpans(IEnumerable<DateTime> days)
        {
            DateTime? first = null;
            DateTime last = default;
            foreach(DateTime day in days.Distinct().OrderBy(day => day))
            {
                if(first.HasValue && day == last.AddDays(1))
                {
                    last = day;
                    continue;
                }

                if(first.HasValue)
                {
                    yield return new DaySpan(first.Value, last);
                }

                first = day;
                last = day;
            }

            if(first.HasValue)
            {
                yield return new DaySpan(first.Value, last);
            }
        }

        private async Task<BatchReport> RunInTurnAsync(
            ICachedSchema schema,
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            decimal maxCostUsd,
            IProgress<BatchProgress> progress,
            CancellationToken cancellationToken)
        {
            BatchCounts counts = new();
            Dictionary<string, List<DateTime>> missing = await this.FindMissingAsync(
                schema,
                dataset,
                symbols.Distinct(StringComparer.Ordinal).ToList(),
                startUtc,
                endUtc,
                counts,
                cancellationToken).ConfigureAwait(false);
            if(missing.Count == 0)
            {
                this.logger.BatchNothingMissing(schema.Name, dataset);
                return EmptyReport(counts);
            }

            // only final days are asked for: the others are left to the time-series calls once Databento finishes them
            DateTime firstMissing = missing.Values.SelectMany(days => days).Min();
            DateTime lastMissing = missing.Values.SelectMany(days => days).Max();
            DayAvailability dayAvailability = await this.availability.GetDayAvailabilityAsync(
                this.jsonClient,
                dataset,
                schema.Name,
                firstMissing,
                lastMissing,
                cancellationToken).ConfigureAwait(false);
            foreach(KeyValuePair<string, List<DateTime>> symbolDays in missing)
            {
                counts.DaysLeftOut.UnionWith(symbolDays.Value.Where(day => !dayAvailability.IsFinal(day)));
                symbolDays.Value.RemoveAll(day => !dayAvailability.IsFinal(day));
            }

            if(this.logger.IsEnabled(LogLevel.Debug))
            {
                this.logger.BatchDaysMissing(missing.Values.Sum(days => days.Count), schema.Name, dataset, counts.AlreadyCached, counts.DaysLeftOut.Count);
            }

            List<BatchJobRequest> queries = this.BuildQueries(schema, dataset, missing);
            if(queries.Count == 0)
            {
                this.logger.BatchNothingMissing(schema.Name, dataset);
                return EmptyReport(counts);
            }

            List<BatchJob> reusable = await this.ListReusableJobsAsync(cancellationToken).ConfigureAwait(false);
            List<string> reusedJobIds = new();
            List<BatchJobRequest> newQueries = new();
            foreach(BatchJobRequest query in queries)
            {
                BatchJob match = reusable.FirstOrDefault(job => Covers(job, query));
                if(match != null)
                {
                    if(!reusedJobIds.Contains(match.JobId, StringComparer.Ordinal))
                    {
                        reusedJobIds.Add(match.JobId);
                        this.logger.BatchJobReused(match.JobId, schema.Name, dataset);
                    }
                }
                else
                {
                    newQueries.Add(query);
                }
            }

            List<string> newJobIds = await this.PriceAndSubmitAsync(schema, dataset, newQueries, maxCostUsd, cancellationToken).ConfigureAwait(false);
            decimal costUsd = await this.DownloadAllAsync(schema, reusedJobIds, newJobIds, counts, progress, cancellationToken).ConfigureAwait(false);
            return ToReport(counts, newJobIds, reusedJobIds, costUsd);
        }

        /// <summary>
        /// Builds the queries for the missing final days: a run of consecutive days per query, so no cached or unfinished day between two missing ones is bought; symbols in ordinal order,
        /// so the same call chunks them the same way again
        /// </summary>
        private List<BatchJobRequest> BuildQueries(ICachedSchema schema, string dataset, Dictionary<string, List<DateTime>> missing)
        {
            return missing
                .SelectMany(symbolDays => ToDaySpans(symbolDays.Value).Select(daySpan => new KeyValuePair<DaySpan, string>(daySpan, symbolDays.Key)))
                .GroupBy(pair => pair.Key, pair => pair.Value)
                .OrderBy(span => span.Key.First)
                .SelectMany(span => span
                    .OrderBy(symbol => symbol, StringComparer.Ordinal)
                    .Chunk(this.options.MaxSymbolsPerRequest)
                    .Select(chunk => CreateRequest(dataset, schema.Name, chunk, span.Key)))
                .ToList();
        }

        /// <summary>
        /// Prices every new job and refuses them all together above the ceiling, before any is submitted; then submits them
        /// </summary>
        /// <returns>The submitted jobs' ids, in the queries' order</returns>
        /// <exception cref="BatchJobTooExpensiveException">The jobs together would cost more than the ceiling</exception>
        private async Task<List<string>> PriceAndSubmitAsync(ICachedSchema schema, string dataset, List<BatchJobRequest> newQueries, decimal maxCostUsd, CancellationToken cancellationToken)
        {
            decimal totalEstimateUsd = 0m;
            List<decimal> estimatesUsd = new();
            foreach(BatchJobRequest query in newQueries)
            {
                double costUsd = await this.jsonClient.GetCostAsync(query.Dataset, query.Symbols, query.Schema, query.StartUtc, query.EndUtc, cancellationToken).ConfigureAwait(false);
                estimatesUsd.Add(ToDecimal(costUsd));
                totalEstimateUsd += estimatesUsd[^1];
            }

            if(totalEstimateUsd > maxCostUsd)
            {
                this.logger.BatchJobsTooExpensive(newQueries.Count, totalEstimateUsd, maxCostUsd);
                throw new BatchJobTooExpensiveException(totalEstimateUsd, maxCostUsd);
            }

            if(newQueries.Count > 0)
            {
                this.logger.BatchJobsPriced(newQueries.Count, totalEstimateUsd, maxCostUsd);
            }

            List<string> newJobIds = new();
            for(int i = 0; i < newQueries.Count; ++i)
            {
                BatchJobRequest query = newQueries[i];
                string jobId = await this.SubmitAsync(query, cancellationToken).ConfigureAwait(false);
                newJobIds.Add(jobId);
                this.logger.BatchJobSubmitted(jobId, schema.Name, dataset, query.Symbols, query.StartUtc, query.EndUtc, estimatesUsd[i]);
            }

            return newJobIds;
        }

        /// <summary>
        /// Submits a job. When no answer comes, the job may exist all the same, so the account's jobs are listed first: one that covers the query is this one,
        /// and only without one is it submitted again. The last attempt's error is thrown when it created no job either.
        /// </summary>
        /// <returns>The job's id</returns>
        private async Task<string> SubmitAsync(BatchJobRequest query, CancellationToken cancellationToken)
        {
            for(int attempt = 1; ; ++attempt)
            {
                Exception failure;
                try
                {
                    BatchJob submitted = await this.jsonClient.SubmitBatchJobAsync(query, cancellationToken).ConfigureAwait(false);
                    return submitted.JobId;
                }
                catch(Exception ex) when(IsWithoutAnswer(ex, cancellationToken))
                {
                    failure = ex;
                    this.logger.BatchJobSubmissionUnanswered(query.Schema, query.Dataset, attempt, MaxSubmitAttempts, ex);
                }

                BatchJob created = await this.FindCreatedJobAsync(query, failure, cancellationToken).ConfigureAwait(false);
                if(created != null)
                {
                    this.logger.BatchJobCreatedAllTheSame(created.JobId);
                    return created.JobId;
                }

                if(attempt >= MaxSubmitAttempts)
                {
                    ExceptionDispatchInfo.Capture(failure).Throw();
                }
            }
        }

        /// <summary>
        /// Looks for the job of a submission that got no answer, every <see cref="CreatedJobCheckInterval"/> until it is listed or <see cref="MaxCreatedJobChecks"/> listings lack it.
        /// A listing without an answer counts as one that lacks it, except the last: a job must not be submitted again unless it is known not to be there.
        /// </summary>
        /// <returns>The job, or <c>null</c> when none covers the query</returns>
        /// <exception cref="IOException">The last listing got no answer either, so whether the job was created is unknown; the submission's error is inside</exception>
        private async Task<BatchJob> FindCreatedJobAsync(BatchJobRequest query, Exception submitFailure, CancellationToken cancellationToken)
        {
            BatchJob created = null;
            for(int check = 1; created == null && check <= MaxCreatedJobChecks; ++check)
            {
                await Task.Delay(CreatedJobCheckInterval, this.options.Clock, cancellationToken).ConfigureAwait(false);
                try
                {
                    List<BatchJob> listed = await this.ListReusableJobsAsync(cancellationToken).ConfigureAwait(false);
                    created = listed.FirstOrDefault(job => Covers(job, query));
                }
                catch(Exception ex) when(IsWithoutAnswer(ex, cancellationToken))
                {
                    this.logger.BatchJobsListingUnanswered(check, MaxCreatedJobChecks, ex);
                    if(check == MaxCreatedJobChecks)
                    {
                        throw new IOException(
                            Invariant($"The submission of a batch job for {query.Schema} of {query.Dataset} got no answer, and neither did listing the account's jobs, so it is not known whether ")
                                + "the submission reached Databento: the job may exist. A next call reuses it if it does.",
                            submitFailure);
                    }
                }
            }

            return created;
        }

        /// <summary>
        /// Tells whether a request failed without Databento's answer, or with one cut short: a connection not made or dropped, or a timeout. A canceled call is not one.
        /// </summary>
        private static bool IsWithoutAnswer(Exception exception, CancellationToken cancellationToken)
        {
            return exception is HttpRequestException or IOException or TimeoutException || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested);
        }

        /// <summary>
        /// Downloads every job, the reused ones first, into the cache; every job is downloaded even when one fails, so no paid job is left behind,
        /// and then one failure is thrown as it is, several together
        /// </summary>
        /// <returns>What the new jobs cost</returns>
        private async Task<decimal> DownloadAllAsync(
            ICachedSchema schema,
            List<string> reusedJobIds,
            List<string> newJobIds,
            BatchCounts counts,
            IProgress<BatchProgress> progress,
            CancellationToken cancellationToken)
        {
            decimal costUsd = 0m;
            List<Exception> failures = new();
            List<string> jobIds = reusedJobIds.Concat(newJobIds).ToList();
            BatchProgressTeller teller = new(progress, this.options.Clock, jobIds.Count);
            for(int jobIndex = 0; jobIndex < jobIds.Count; ++jobIndex)
            {
                string jobId = jobIds[jobIndex];
                teller.StartJob(jobId, jobIndex + 1);
                try
                {
                    BatchJob doneJob = await this.WaitUntilDoneAsync(jobId, progress == null ? null : teller, cancellationToken).ConfigureAwait(false);
                    if(newJobIds.Contains(jobId, StringComparer.Ordinal))
                    {
                        costUsd += doneJob.CostUsd ?? 0m;
                    }

                    counts.Add(await this.DownloadAndIngestAsync(schema, jobId, progress == null ? null : teller, cancellationToken).ConfigureAwait(false));
                }
                catch(Exception ex) when(ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    this.logger.BatchJobFailed(jobId, ex);
                    failures.Add(ex);
                }
            }

            if(failures.Count == 1)
            {
                ExceptionDispatchInfo.Capture(failures[0]).Throw();
            }

            if(failures.Count > 1)
            {
                throw new AggregateException(Invariant($"{failures.Count} batch jobs could not be saved; the others were. A next call downloads them again at no cost while they last."), failures);
            }

            return costUsd;
        }

        private static BatchJobRequest CreateRequest(string dataset, string schema, string[] symbols, DaySpan span)
        {
            return new BatchJobRequest
            {
                Dataset = dataset,
                Symbols = symbols,
                Schema = schema,
                StartUtc = new DateTimeOffset(span.First, TimeSpan.Zero),
                EndUtc = new DateTimeOffset(span.Last.AddDays(1), TimeSpan.Zero),
                Encoding = BatchEncoding.Dbn,
                Compression = BatchCompression.Zstd,
                SplitDuration = BatchSplitDuration.Day,
                SplitSymbols = true,
                MapSymbols = false,
            };
        }

        /// <summary>
        /// Tells whether a job submitted before holds a query's data: the same dataset and schema, raw symbols including the query's, a range covering its days, no record limit,
        /// and files the cache reads (DBN or JSON, any compression or split)
        /// </summary>
        private static bool Covers(BatchJob job, BatchJobRequest query)
        {
            return string.Equals(job.Dataset, query.Dataset, StringComparison.Ordinal)
                && string.Equals(job.Schema, query.Schema, StringComparison.Ordinal)
                && string.Equals(job.StypeIn, SymbolTypes.RawSymbol, StringComparison.Ordinal)
                && job.Symbols != null && job.Symbols.ToHashSet(StringComparer.Ordinal).IsSupersetOf(query.Symbols)
                && job.Start <= query.StartUtc && job.End >= query.EndUtc
                && (string.Equals(job.Encoding, "dbn", StringComparison.Ordinal) || string.Equals(job.Encoding, "json", StringComparison.Ordinal))
                && job.Limit == null;
        }

        /// <summary>
        /// The report of a call that bought nothing
        /// </summary>
        private static BatchReport EmptyReport(BatchCounts counts)
        {
            return ToReport(counts, Array.Empty<string>(), Array.Empty<string>(), 0m);
        }

        private static BatchReport ToReport(BatchCounts counts, IReadOnlyList<string> jobIds, IReadOnlyList<string> reusedJobIds, decimal costUsd)
        {
            return new BatchReport(jobIds, reusedJobIds, costUsd, counts.Saved, counts.SavedEmpty, counts.AlreadyCached, counts.DaysLeftOut.ToList());
        }

        /// <summary>
        /// Converts a price at 15 significant digits. A cast does so up to .NET 10; from .NET 11 it keeps the double's binary error, which puts a price of 7.4 above a ceiling of 7.4.
        /// </summary>
        private static decimal ToDecimal(double costUsd)
        {
            return decimal.Parse(costUsd.ToString("G15", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture);
        }

        private static string ToHex(byte[] hash)
        {
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        /// <summary>
        /// Finds each symbol's UTC days in the range the cache does not hold, from their day files and archive indexes alone
        /// </summary>
        /// <exception cref="InvalidDataException">An archive file that may hold a day cannot be read: buying its month again is left to the caller</exception>
        private async Task<Dictionary<string, List<DateTime>>> FindMissingAsync(
            ICachedSchema schema,
            string dataset,
            List<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            BatchCounts counts,
            CancellationToken cancellationToken)
        {
            Dictionary<string, List<DateTime>> missing = new(StringComparer.Ordinal);
            DateTime last = endUtc.UtcDateTime.AddTicks(-1).Date;
            for(DateTime day = startUtc.UtcDateTime.Date; day <= last; day = day.AddDays(1))
            {
                DateTime utcDay = DateTime.SpecifyKind(day, DateTimeKind.Utc);
                CacheMonthFolder monthFolder = this.store.GetMonthFolder(dataset, schema.Name, utcDay);
                foreach(string symbol in symbols)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if(await schema.ContainsAsync(this.store, monthFolder, symbol, utcDay, true, cancellationToken).ConfigureAwait(false))
                    {
                        ++counts.AlreadyCached;
                        continue;
                    }

                    if(!missing.TryGetValue(symbol, out List<DateTime> days))
                    {
                        days = new List<DateTime>();
                        missing.Add(symbol, days);
                    }

                    days.Add(utcDay);
                }
            }

            return missing;
        }

        /// <summary>
        /// Lists the account's jobs that are queued, processing or done and stay downloadable a while yet, with their queries
        /// </summary>
        private async Task<List<BatchJob>> ListReusableJobsAsync(CancellationToken cancellationToken)
        {
            DateTimeOffset now = this.options.Clock.GetUtcNow();
            BatchJob[] listed = await this.jsonClient.ListBatchJobsAsync(LiveStates, now - ReuseLookBack, cancellationToken).ConfigureAwait(false);
            List<BatchJob> reusable = new();
            foreach(BatchJob job in listed)
            {
                // the list carries only each job's id and state: its query comes with its details, which a done job keeps
                if(!this.doneJobs.TryGetValue(job.JobId, out BatchJob details))
                {
                    details = await this.jsonClient.GetBatchJobDetailsAsync(job.JobId, cancellationToken).ConfigureAwait(false);
                    if(string.Equals(details.State, BatchJobStates.Done, StringComparison.Ordinal))
                    {
                        this.doneJobs[job.JobId] = details;
                    }
                }

                if(LiveStates.Contains(details.State, StringComparer.Ordinal) && (details.TsExpiration == null || details.TsExpiration > now + ReuseMargin))
                {
                    reusable.Add(details);
                }
            }

            return reusable;
        }

        /// <summary>
        /// Waits for a job to be done, asking for its state every <see cref="CachedDatabentoClientOptions.BatchPollInterval"/>
        /// and logging it when it changes and at the first poll <see cref="WaitLogInterval"/> or more after the last line
        /// </summary>
        /// <exception cref="InvalidOperationException">The job expired before it was downloaded</exception>
        private async Task<BatchJob> WaitUntilDoneAsync(string jobId, BatchProgressTeller teller, CancellationToken cancellationToken)
        {
            long waitStart = this.options.Clock.GetTimestamp();
            string loggedState = null;
            TimeSpan loggedAt = TimeSpan.Zero;
            while(true)
            {
                BatchJob job = await this.jsonClient.GetBatchJobDetailsAsync(jobId, cancellationToken).ConfigureAwait(false);
                teller?.ReportWaiting(job.Progress);
                if(string.Equals(job.State, BatchJobStates.Done, StringComparison.Ordinal))
                {
                    this.logger.BatchJobDone(jobId);
                    return job;
                }

                if(!string.Equals(job.State, BatchJobStates.Queued, StringComparison.Ordinal) && !string.Equals(job.State, BatchJobStates.Processing, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(Invariant($"Batch job {jobId} is {job.State}: its files can no longer be downloaded."));
                }

                TimeSpan waited = this.options.Clock.GetElapsedTime(waitStart);
                if(!string.Equals(job.State, loggedState, StringComparison.Ordinal) || waited - loggedAt >= WaitLogInterval)
                {
                    this.logger.BatchJobWaiting(jobId, job.State, job.Progress, waited);
                    loggedState = job.State;
                    loggedAt = waited;
                }

                await Task.Delay(this.options.BatchPollInterval, this.options.Clock, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Downloads a done job's files into a folder of their own, checks each against its SHA-256, and saves them as day files
        /// </summary>
        /// <exception cref="InvalidDataException">A file does not match its hash, or the folder is not one the cache takes</exception>
        private async Task<BatchCounts> DownloadAndIngestAsync(ICachedSchema schema, string jobId, BatchProgressTeller teller, CancellationToken cancellationToken)
        {
            string downloadFolder = Path.Combine(BatchIngestion.GetWorkFolder(this.options), Invariant($"{jobId}_{Guid.NewGuid():N}"));
            Directory.CreateDirectory(downloadFolder);
            try
            {
                BatchFile[] files = await this.jsonClient.ListBatchFilesAsync(jobId, cancellationToken).ConfigureAwait(false);
                teller?.StartDownload(files.Length, files.Sum(file => Convert.ToInt64(file.Size, CultureInfo.InvariantCulture)));
                foreach(BatchFile file in files)
                {
                    string path = Path.Combine(downloadFolder, Path.GetFileName(file.Filename));
                    using(IncrementalHash sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                    {
                        Stream downloadStream = await this.jsonClient.DownloadBatchFileAsync(file.HttpsUrl, cancellationToken).ConfigureAwait(false);
                        await using(downloadStream.ConfigureAwait(false))
                        {
                            FileStream targetFileStream = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                            await using(targetFileStream.ConfigureAwait(false))
                            {
                                byte[] downloadBuffer = new byte[81920];
                                int bytesRead;
                                while((bytesRead = await downloadStream.ReadAsync(downloadBuffer, cancellationToken).ConfigureAwait(false)) > 0)
                                {
                                    sha256.AppendData(downloadBuffer, 0, bytesRead);
                                    await targetFileStream.WriteAsync(downloadBuffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
                                    teller?.CountBytesDownloaded(bytesRead);
                                }
                            }
                        }

                        string sha256Hex = ToHex(sha256.GetHashAndReset());
                        if(file.Hash != null
                            && file.Hash.StartsWith(Sha256HashPrefix, StringComparison.Ordinal)
                            && !string.Equals(file.Hash.Substring(Sha256HashPrefix.Length), sha256Hex, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidDataException(Invariant($"{file.Filename} of batch job {jobId} downloaded with SHA-256 {sha256Hex}, where Databento lists {file.Hash}."));
                        }
                    }

                    teller?.CountFileDownloaded();
                }

                BatchFolder batchFolder = BatchFolder.Read(downloadFolder, filesChecked: true);
                if(!string.Equals(batchFolder.Schema, schema.Name, StringComparison.Ordinal))
                {
                    throw new InvalidDataException(Invariant($"Batch job {jobId} holds {batchFolder.Schema}, not {schema.Name}."));
                }

                teller?.StartSaving(batchFolder.DataFiles.Count);
                BatchCounts counts = await schema.IngestAsync(this.ingestion, batchFolder, teller == null ? null : teller.CountFileRead, cancellationToken).ConfigureAwait(false);
                this.logger.BatchJobIngested(jobId, files.Length, counts.Saved, counts.SavedEmpty, counts.AlreadyCached, counts.DaysLeftOut.Count);
                return counts;
            }
            finally
            {
                try
                {
                    Directory.Delete(downloadFolder, recursive: true);
                }
                catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException)
                {
                    // a temporary folder; the system clears it
                }
            }
        }
    }
}
