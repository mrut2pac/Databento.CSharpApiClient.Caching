using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Databento.CSharpApiClient.Caching
{
    public sealed partial class CachedDatabentoClient
    {
        /// <summary>
        /// Saves the symbol-days a range lacks through Databento batch jobs, and returns once they are saved: for ranges too large for the time-series calls.
        /// Only final days are asked for, each run of consecutive missing days apart (DBN, zstd, split by day and symbol); a job submitted before whose symbols and range cover a query,
        /// and not expired, is downloaded again at no cost instead.
        /// </summary>
        /// <remarks>
        /// Runs on one cache root take turns; a second owner of the root fails when it opens, so no other process runs one beside them.
        /// A client that is not the cache's <see cref="CacheRole.Owner"/> throws <see cref="InvalidOperationException"/>.
        /// </remarks>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="schema">Databento schema the cache holds, e.g. <c>cbbo-1m</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive; its whole UTC day is asked for</param>
        /// <param name="endUtc">End of the range, exclusive; its whole UTC day is asked for</param>
        /// <param name="maxCostUsd">The most the new jobs may cost together, USD, as Databento prices them before they are submitted</param>
        /// <param name="cancellationToken">Cancellation token; a job already submitted keeps running and is reused by the next call</param>
        /// <returns>What was saved, the jobs and what they cost</returns>
        /// <exception cref="BatchJobTooExpensiveException">The new jobs would cost more than <paramref name="maxCostUsd"/>; nothing was submitted</exception>
        /// <exception cref="InvalidOperationException">A job expired before it was downloaded, or the client is not the cache's <see cref="CacheRole.Owner"/></exception>
        /// <exception cref="InvalidDataException">A downloaded file does not match its SHA-256</exception>
        public Task<BatchReport> RunBatchJobAsync(
            string dataset,
            string schema,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            decimal maxCostUsd,
            CancellationToken cancellationToken = default)
        {
            return this.batchJobs.RunBatchJobsAsync(dataset, schema, symbols, startUtc, endUtc, maxCostUsd, null, cancellationToken);
        }

        /// <summary>
        /// Saves the symbol-days a range lacks through Databento batch jobs,
        /// as <see cref="RunBatchJobAsync(string, string, IReadOnlyList{string}, DateTimeOffset, DateTimeOffset, decimal, CancellationToken)"/> does, telling where it is:
        /// at each poll of a job Databento runs, with Databento's own percent; as the job's files download, by their bytes; and as its day files are saved, by the files read
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="schema">Databento schema the cache holds, e.g. <c>cbbo-1m</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive; its whole UTC day is asked for</param>
        /// <param name="endUtc">End of the range, exclusive; its whole UTC day is asked for</param>
        /// <param name="maxCostUsd">The most the new jobs may cost together, USD, as Databento prices them before they are submitted</param>
        /// <param name="progress">What is told where the call is; <c>null</c> for nothing. It is told on the call's thread, one report at a time;
        /// a handler that throws loses its report and changes nothing.</param>
        /// <param name="cancellationToken">Cancellation token; a job already submitted keeps running and is reused by the next call</param>
        /// <returns>What was saved, the jobs and what they cost</returns>
        /// <exception cref="BatchJobTooExpensiveException">The new jobs would cost more than <paramref name="maxCostUsd"/>; nothing was submitted</exception>
        /// <exception cref="InvalidOperationException">A job expired before it was downloaded, or the client is not the cache's <see cref="CacheRole.Owner"/></exception>
        /// <exception cref="InvalidDataException">A downloaded file does not match its SHA-256</exception>
        public Task<BatchReport> RunBatchJobAsync(
            string dataset,
            string schema,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            decimal maxCostUsd,
            IProgress<BatchProgress> progress,
            CancellationToken cancellationToken = default)
        {
            return this.batchJobs.RunBatchJobsAsync(dataset, schema, symbols, startUtc, endUtc, maxCostUsd, progress, cancellationToken);
        }

        /// <summary>
        /// Saves the symbol-days a range lacks through Databento batch jobs;
        /// see <see cref="RunBatchJobAsync(string, string, IReadOnlyList{string}, DateTimeOffset, DateTimeOffset, decimal, CancellationToken)"/>
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="schema">Databento schema the cache holds, e.g. <c>cbbo-1m</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive; its whole UTC day is asked for</param>
        /// <param name="endUtc">End of the range, exclusive; its whole UTC day is asked for</param>
        /// <param name="maxCostUsd">The most the new jobs may cost together, USD</param>
        /// <returns>What was saved, the jobs and what they cost</returns>
        public BatchReport RunBatchJob(string dataset, string schema, IReadOnlyList<string> symbols, DateTimeOffset startUtc, DateTimeOffset endUtc, decimal maxCostUsd)
        {
            return this.RunBatchJobAsync(dataset, schema, symbols, startUtc, endUtc, maxCostUsd).GetAwaiter().GetResult();
        }

        /// <summary>
        /// Saves a Databento batch download folder made by any tool as day files: DBN or JSON, zstd or not, split by day, week, month or none, by symbol or by size.
        /// Only the final days its range holds whole are saved, settled by the client's clock and available, and a symbol-day the cache holds is left as it is. Every file
        /// <c>manifest.json</c> lists, <c>metadata.json</c>, <c>condition.json</c> and <c>symbology.json</c> among them, must be there at its size and SHA-256 before any day is saved.
        /// </summary>
        /// <param name="folder">The folder, with the <c>metadata.json</c> and <c>condition.json</c> Databento puts in it, and its <c>manifest.json</c>, which a folder split by size needs</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>What was saved, and the days left out</returns>
        /// <exception cref="InvalidDataException">The folder is not one the cache takes: no metadata, CSV files, symbols other than raw, a schema the cache does not hold, a data file not
        /// as the manifest lists it, or a folder split by size with no manifest</exception>
        /// <exception cref="InvalidOperationException">The client is not the cache's <see cref="CacheRole.Owner"/></exception>
        public Task<BatchReport> IngestBatchFolderAsync(string folder, CancellationToken cancellationToken = default)
        {
            return this.batchJobs.IngestFolderAsync(folder, null, cancellationToken);
        }

        /// <summary>
        /// Saves a Databento batch download folder made by any tool as day files, as <see cref="IngestBatchFolderAsync(string, CancellationToken)"/> does, telling where it is:
        /// as the saving starts and after each data file is read
        /// </summary>
        /// <param name="folder">The folder, with the <c>metadata.json</c> and <c>condition.json</c> Databento puts in it, and its <c>manifest.json</c>, which a folder split by size needs</param>
        /// <param name="progress">What is told where the call is; <c>null</c> for nothing. It is told on the call's thread, one report at a time;
        /// a handler that throws loses its report and changes nothing.</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>What was saved, and the days left out</returns>
        /// <exception cref="InvalidDataException">The folder is not one the cache takes: no metadata, CSV files, symbols other than raw, a schema the cache does not hold, a data file not
        /// as the manifest lists it, or a folder split by size with no manifest</exception>
        /// <exception cref="InvalidOperationException">The client is not the cache's <see cref="CacheRole.Owner"/></exception>
        public Task<BatchReport> IngestBatchFolderAsync(string folder, IProgress<BatchProgress> progress, CancellationToken cancellationToken = default)
        {
            return this.batchJobs.IngestFolderAsync(folder, progress, cancellationToken);
        }

        /// <summary>
        /// Saves a Databento batch download folder made by any tool as day files; see <see cref="IngestBatchFolderAsync(string, CancellationToken)"/>
        /// </summary>
        /// <param name="folder">The folder, with the <c>metadata.json</c> and <c>condition.json</c> Databento puts in it, and its <c>manifest.json</c>, which a folder split by size needs</param>
        /// <returns>What was saved, and the days left out</returns>
        public BatchReport IngestBatchFolder(string folder)
        {
            return this.IngestBatchFolderAsync(folder).GetAwaiter().GetResult();
        }
    }
}
