// Ignore Spelling: Bbo Cbbo Tcbbo Ohlcv

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Metadata;
using Databento.CSharpApiClient.DataModel.Symbology;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// The calls of <see cref="CachedDatabentoClient"/>: the client's time-series calls with a <see cref="CacheMode"/>, the batch jobs, Databento's metadata and symbology calls,
    /// passed through uncached, and the event for unreadable archive files. Code written against it can be handed a fake in tests.
    /// As an <see cref="IDatabentoTimeseriesClient"/> it serves every call with <see cref="CacheMode.Use"/>
    /// (as <see cref="CacheMode.CacheOnly"/> on a <see cref="CacheRole.Reader"/> or <see cref="CacheRole.Offline"/> client), so code that takes either client takes the cache too.
    /// <see cref="CachedDatabentoClientExtensions"/> adds the one-symbol and synchronous forms of each call.
    /// </summary>
    /// <remarks>
    /// An implementation writes only the calls with a <see cref="CacheMode"/>: default implementations here serve the client's own calls through them with <see cref="CacheMode.Use"/>.
    /// Unlike the Databento clients, the cache refuses <c>ALL_SYMBOLS</c> with an <see cref="ArgumentException"/>: it keeps each symbol's days apart, so it needs the raw symbols.
    /// Each time-series call returns a new array the caller owns. A call added in a later version comes with a default implementation that throws <see cref="NotSupportedException"/>,
    /// so implementations written against this version keep compiling.
    /// <para>
    /// A day the cache does not hold throws <see cref="NotCachedException"/> where it is not downloaded. An <see cref="System.IO.IOException"/> never means that:
    /// the cache could not be read or written just then, as <see cref="CachedDatabentoClient"/> says. One for a cache file another process holds is temporary, and the same call can be tried again.
    /// </para>
    /// </remarks>
    public interface ICachedDatabentoClient : IDatabentoTimeseriesClient
    {
        /// <summary>
        /// Raised once per archive file per UTC day when an archive file cannot be read, for the host to alarm on
        /// </summary>
        event EventHandler<ArchiveFileUnreadableEventArgs> ArchiveFileUnreadable;

        /// <summary>
        /// Gets consolidated BBO 1-second snapshots for several symbols, from the cache where it holds them; only the symbol-days it does not hold are downloaded
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order: a new array the caller owns</returns>
        Task<ICbboRecord[]> GetCbbo1sAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Gets consolidated BBO 1-minute snapshots for several symbols, from the cache where it holds them; only the symbol-days it does not hold are downloaded
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order: a new array the caller owns</returns>
        Task<ICbboRecord[]> GetCbbo1mAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Gets BBO 1-second snapshots for several symbols, from the cache where it holds them; only the symbol-days it does not hold are downloaded
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order: a new array the caller owns</returns>
        Task<IBboRecord[]> GetBbo1sAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Gets BBO 1-minute snapshots for several symbols, from the cache where it holds them; only the symbol-days it does not hold are downloaded
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order: a new array the caller owns</returns>
        Task<IBboRecord[]> GetBbo1mAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Gets trades, each with the consolidated BBO just before it, for several symbols, from the cache where it holds them; only the symbol-days it does not hold are downloaded
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order: a new array the caller owns</returns>
        Task<ITcbboRecord[]> GetTcbboAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Gets trades for several symbols, from the cache where it holds them; only the symbol-days it does not hold are downloaded
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order: a new array the caller owns</returns>
        Task<ITradeRecord[]> GetTradesAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Gets 1-second OHLCV bars for several symbols, from the cache where it holds them; only the symbol-days it does not hold are downloaded
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order: a new array the caller owns</returns>
        Task<IOhlcvRecord[]> GetOhlcv1sAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Gets 1-minute OHLCV bars for several symbols, from the cache where it holds them; only the symbol-days it does not hold are downloaded
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order: a new array the caller owns</returns>
        Task<IOhlcvRecord[]> GetOhlcv1mAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Gets 1-hour OHLCV bars for several symbols, from the cache where it holds them; only the symbol-days it does not hold are downloaded
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order: a new array the caller owns</returns>
        Task<IOhlcvRecord[]> GetOhlcv1hAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Gets daily OHLCV bars for several symbols, from the cache where it holds them; only the symbol-days it does not hold are downloaded
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order: a new array the caller owns</returns>
        Task<IOhlcvRecord[]> GetOhlcv1dAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Gets statistics, such as settlement prices and open interest, for several symbols, from the cache where it holds them; only the symbol-days it does not hold are downloaded
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order: a new array the caller owns</returns>
        Task<IStatisticsRecord[]> GetStatisticsAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Gets trades, each with the venue's best bid and offer just before it, for several symbols, from the cache where it holds them; only the symbol-days it does not hold are downloaded
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>XNAS.ITCH</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order: a new array the caller owns</returns>
        Task<ITbboRecord[]> GetTbboAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException("GetTbboAsync is not implemented.");
        }

        /// <summary>
        /// Streams market-by-order records for several symbols, so a front-month day of several GB is never held whole: a cached day is read a slice at a time, and a day not cached is
        /// downloaded, a symbol-day per request, into its day file as it arrives and served from there. A day that is not final yet is served as it arrives and not saved.
        /// The symbols are merged by <c>ts_recv</c>, a tie in the order given; each symbol's records come in the order Databento sent them. For symbol by symbol instead, call the one-symbol overload
        /// for each symbol: it holds one slice instead of one per symbol.
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>GLBX.MDP3</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read; with <see cref="CacheMode.CacheOnly"/>, a symbol-day the cache lacks throws before any record is served</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, read only as they are asked for; a refusal past the available end, with <see cref="AvailableEndRefusal.Throw"/>, is thrown once the day it cut
        /// is served</returns>
        IAsyncEnumerable<IMboRecord> StreamMboAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException("StreamMboAsync is not implemented.");
        }

        /// <summary>
        /// Gets market-by-order records for several symbols, from the cache where it holds them, gathered into one array: a front-month day is several GB as an array, so stream a range
        /// of any size with <see cref="StreamMboAsync(string, IReadOnlyList{string}, DateTimeOffset, DateTimeOffset, CacheMode, CancellationToken)"/> instead.
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>GLBX.MDP3</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, merged by <c>ts_recv</c>: a new array the caller owns</returns>
        Task<IMboRecord[]> GetMboAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException("GetMboAsync is not implemented.");
        }

        /// <summary>
        /// Gets auction imbalances for several symbols, from the cache where it holds them; only the symbol-days it does not hold are downloaded
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>XNAS.ITCH</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order: a new array the caller owns</returns>
        Task<IImbalanceRecord[]> GetImbalanceAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException("GetImbalanceAsync is not implemented.");
        }

        /// <summary>
        /// Gets trading status changes, such as halts, for several symbols, from the cache where it holds them; only the symbol-days it does not hold are downloaded
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>XNAS.ITCH</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order: a new array the caller owns</returns>
        Task<IStatusRecord[]> GetStatusAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException("GetStatusAsync is not implemented.");
        }

        /// <summary>
        /// Saves the symbol-days a range lacks through Databento batch jobs, and returns once they are saved
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="schema">Databento schema the cache holds, e.g. <c>cbbo-1m</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive; its whole UTC day is asked for</param>
        /// <param name="endUtc">End of the range, exclusive; its whole UTC day is asked for</param>
        /// <param name="maxCostUsd">The most the new jobs may cost together, USD, as Databento prices them before they are submitted</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>What was saved, the jobs and what they cost</returns>
        Task<BatchReport> RunBatchJobAsync(
            string dataset,
            string schema,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            decimal maxCostUsd,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Saves the symbol-days a range lacks through Databento batch jobs, and returns once they are saved, telling where it is as it goes
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="schema">Databento schema the cache holds, e.g. <c>cbbo-1m</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive; its whole UTC day is asked for</param>
        /// <param name="endUtc">End of the range, exclusive; its whole UTC day is asked for</param>
        /// <param name="maxCostUsd">The most the new jobs may cost together, USD, as Databento prices them before they are submitted</param>
        /// <param name="progress">What is told at each poll of a job, as its files download and as its day files are saved; <c>null</c> for nothing.
        /// A handler that throws loses its report and changes nothing.</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>What was saved, the jobs and what they cost</returns>
        Task<BatchReport> RunBatchJobAsync(
            string dataset,
            string schema,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            decimal maxCostUsd,
            IProgress<BatchProgress> progress,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException("RunBatchJobAsync with progress is not implemented.");
        }

        /// <summary>
        /// Saves a Databento batch download folder made by any tool as day files
        /// </summary>
        /// <param name="folder">The folder, with the <c>metadata.json</c> and <c>condition.json</c> Databento puts in it</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>What was saved, and the days left out</returns>
        Task<BatchReport> IngestBatchFolderAsync(string folder, CancellationToken cancellationToken = default);

        /// <summary>
        /// Saves a Databento batch download folder made by any tool as day files, telling where it is as it goes
        /// </summary>
        /// <param name="folder">The folder, with the <c>metadata.json</c> and <c>condition.json</c> Databento puts in it</param>
        /// <param name="progress">What is told as the saving starts and after each data file is read; <c>null</c> for nothing. A handler that throws loses its report and changes nothing.</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>What was saved, and the days left out</returns>
        Task<BatchReport> IngestBatchFolderAsync(string folder, IProgress<BatchProgress> progress, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException("IngestBatchFolderAsync with progress is not implemented.");
        }

        /// <summary>
        /// Makes sure the cache holds a range's symbol-days, returning no records: finds the cached ones by day file name and the archive's index, reading no record, and downloads only the others,
        /// saving them as the time-series calls with <see cref="CacheMode.Use"/> do. For a host that hydrates the cache for many symbols at once and reads the records later, or never.
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="schema">Databento schema the cache holds, e.g. <c>cbbo-1m</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive; its whole UTC day is made sure of</param>
        /// <param name="endUtc">End of the range, exclusive; its whole UTC day is made sure of</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The symbol-days found cached, saved, and still not cached</returns>
        /// <exception cref="InvalidOperationException">The client is not the cache's <see cref="CacheRole.Owner"/></exception>
        /// <exception cref="Databento.CSharpApiClient.Exceptions.DatabentoHttpException">Databento refused a download; or, with <see cref="AvailableEndRefusal.Throw"/>,
        /// a download was cut at the available end, thrown once the days before it are saved</exception>
        Task<EnsureCachedReport> EnsureCachedAsync(
            string dataset,
            string schema,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException("EnsureCachedAsync is not implemented.");
        }

        /// <summary>
        /// Makes sure the cache holds a range's symbol-days, returning no records,
        /// as <see cref="EnsureCachedAsync(string, string, IReadOnlyList{string}, DateTimeOffset, DateTimeOffset, CancellationToken)"/> does, telling where it is as it goes
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="schema">Databento schema the cache holds, e.g. <c>cbbo-1m</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive; its whole UTC day is made sure of</param>
        /// <param name="endUtc">End of the range, exclusive; its whole UTC day is made sure of</param>
        /// <param name="progress">What is told once the cache is searched and as each download's symbol-days are done; <c>null</c> for nothing.
        /// A handler that throws loses its report and changes nothing.</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The symbol-days found cached, saved, and still not cached</returns>
        /// <exception cref="InvalidOperationException">The client is not the cache's <see cref="CacheRole.Owner"/></exception>
        /// <exception cref="Databento.CSharpApiClient.Exceptions.DatabentoHttpException">Databento refused a download; or, with <see cref="AvailableEndRefusal.Throw"/>,
        /// a download was cut at the available end, thrown once the days before it are saved</exception>
        Task<EnsureCachedReport> EnsureCachedAsync(
            string dataset,
            string schema,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            IProgress<EnsureCachedProgress> progress,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException("EnsureCachedAsync with progress is not implemented.");
        }

        // as the client's own interface, every call reads the cache
        Task<ICbboRecord[]> IDatabentoTimeseriesClient.GetCbbo1sAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CancellationToken cancellationToken)
        {
            return this.GetCbbo1sAsync(dataset, symbols, startUtc, endUtc, CacheMode.Use, cancellationToken);
        }

        Task<ICbboRecord[]> IDatabentoTimeseriesClient.GetCbbo1mAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CancellationToken cancellationToken)
        {
            return this.GetCbbo1mAsync(dataset, symbols, startUtc, endUtc, CacheMode.Use, cancellationToken);
        }

        Task<IBboRecord[]> IDatabentoTimeseriesClient.GetBbo1sAsync(string dataset, IReadOnlyList<string> symbols, DateTimeOffset startUtc, DateTimeOffset endUtc, CancellationToken cancellationToken)
        {
            return this.GetBbo1sAsync(dataset, symbols, startUtc, endUtc, CacheMode.Use, cancellationToken);
        }

        Task<IBboRecord[]> IDatabentoTimeseriesClient.GetBbo1mAsync(string dataset, IReadOnlyList<string> symbols, DateTimeOffset startUtc, DateTimeOffset endUtc, CancellationToken cancellationToken)
        {
            return this.GetBbo1mAsync(dataset, symbols, startUtc, endUtc, CacheMode.Use, cancellationToken);
        }

        Task<ITcbboRecord[]> IDatabentoTimeseriesClient.GetTcbboAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CancellationToken cancellationToken)
        {
            return this.GetTcbboAsync(dataset, symbols, startUtc, endUtc, CacheMode.Use, cancellationToken);
        }

        Task<ITradeRecord[]> IDatabentoTimeseriesClient.GetTradesAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CancellationToken cancellationToken)
        {
            return this.GetTradesAsync(dataset, symbols, startUtc, endUtc, CacheMode.Use, cancellationToken);
        }

        Task<IOhlcvRecord[]> IDatabentoTimeseriesClient.GetOhlcv1sAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CancellationToken cancellationToken)
        {
            return this.GetOhlcv1sAsync(dataset, symbols, startUtc, endUtc, CacheMode.Use, cancellationToken);
        }

        Task<IOhlcvRecord[]> IDatabentoTimeseriesClient.GetOhlcv1mAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CancellationToken cancellationToken)
        {
            return this.GetOhlcv1mAsync(dataset, symbols, startUtc, endUtc, CacheMode.Use, cancellationToken);
        }

        Task<IOhlcvRecord[]> IDatabentoTimeseriesClient.GetOhlcv1hAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CancellationToken cancellationToken)
        {
            return this.GetOhlcv1hAsync(dataset, symbols, startUtc, endUtc, CacheMode.Use, cancellationToken);
        }

        Task<IOhlcvRecord[]> IDatabentoTimeseriesClient.GetOhlcv1dAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CancellationToken cancellationToken)
        {
            return this.GetOhlcv1dAsync(dataset, symbols, startUtc, endUtc, CacheMode.Use, cancellationToken);
        }

        Task<IStatisticsRecord[]> IDatabentoTimeseriesClient.GetStatisticsAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CancellationToken cancellationToken)
        {
            return this.GetStatisticsAsync(dataset, symbols, startUtc, endUtc, CacheMode.Use, cancellationToken);
        }

        Task<ITbboRecord[]> IDatabentoTimeseriesClient.GetTbboAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CancellationToken cancellationToken)
        {
            return this.GetTbboAsync(dataset, symbols, startUtc, endUtc, CacheMode.Use, cancellationToken);
        }

        Task<IMboRecord[]> IDatabentoTimeseriesClient.GetMboAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CancellationToken cancellationToken)
        {
            return this.GetMboAsync(dataset, symbols, startUtc, endUtc, CacheMode.Use, cancellationToken);
        }

        Task<IImbalanceRecord[]> IDatabentoTimeseriesClient.GetImbalanceAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CancellationToken cancellationToken)
        {
            return this.GetImbalanceAsync(dataset, symbols, startUtc, endUtc, CacheMode.Use, cancellationToken);
        }

        Task<IStatusRecord[]> IDatabentoTimeseriesClient.GetStatusAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CancellationToken cancellationToken)
        {
            return this.GetStatusAsync(dataset, symbols, startUtc, endUtc, CacheMode.Use, cancellationToken);
        }

        /// <summary>
        /// Lists the datasets the API key can reach: Databento's own answer, not cached
        /// </summary>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The dataset codes</returns>
        Task<string[]> ListDatasetsAsync(CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException("ListDatasetsAsync is not implemented.");
        }

        /// <summary>
        /// Lists the schemas of a dataset: Databento's own answer, not cached
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The schema names</returns>
        Task<string[]> ListSchemasAsync(string dataset, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException("ListSchemasAsync is not implemented.");
        }

        /// <summary>
        /// Lists Databento's publishers: Databento's own answer, not cached
        /// </summary>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>Each publisher: its id, dataset and venue</returns>
        Task<PublisherInfo[]> ListPublishersAsync(CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException("ListPublishersAsync is not implemented.");
        }

        /// <summary>
        /// Lists the fields of a schema, with their types: Databento's own answer, not cached
        /// </summary>
        /// <param name="schema">Databento schema, e.g. <c>trades</c></param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>Each field's name and type</returns>
        Task<FieldInfo[]> ListFieldsAsync(string schema, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException("ListFieldsAsync is not implemented.");
        }

        /// <summary>
        /// Lists a dataset's unit prices, per schema: Databento's own answer, not cached
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The unit prices of each feed mode</returns>
        Task<UnitPriceInfo[]> ListUnitPricesAsync(string dataset, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException("ListUnitPricesAsync is not implemented.");
        }

        /// <summary>
        /// Gets a dataset's data-quality condition on one day, or <c>null</c> when the dataset has no entry for it. Without a date it is the latest day's,
        /// which downloads the dataset's whole daily history: Databento's own answer, not cached
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="dateStr">ISO-8601 date, e.g. <c>2026-01-15</c>; <c>null</c> for the latest day</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The day's condition, or <c>null</c></returns>
        Task<DatasetCondition> GetDatasetConditionAsync(string dataset, string dateStr = null, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException("GetDatasetConditionAsync is not implemented.");
        }

        /// <summary>
        /// Gets the range a dataset holds data for, and each schema's: Databento's own answer, not cached
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The dataset's range and each schema's</returns>
        Task<DateRange> GetDatasetRangeAsync(string dataset, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException("GetDatasetRangeAsync is not implemented.");
        }

        /// <summary>
        /// Lists a dataset's daily data-quality conditions, oldest first: Databento's own answer, not cached
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="startDateStr">ISO-8601 first date, inclusive, or <c>null</c></param>
        /// <param name="endDateStr">ISO-8601 last date, inclusive, or <c>null</c></param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>Each day's condition</returns>
        Task<DatasetCondition[]> ListConditionsAsync(string dataset, string startDateStr = null, string endDateStr = null, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException("ListConditionsAsync is not implemented.");
        }

        /// <summary>
        /// Gets the number of records a query would return, without downloading it: Databento's own answer, not cached
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbols">Instrument symbols</param>
        /// <param name="schema">Databento schema, e.g. <c>cbbo-1m</c></param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The record count</returns>
        Task<long> GetRecordCountAsync(string dataset, IReadOnlyList<string> symbols, string schema, DateTimeOffset startUtc, DateTimeOffset endUtc, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException("GetRecordCountAsync is not implemented.");
        }

        /// <summary>
        /// Gets the billable uncompressed size of a query in bytes, without downloading it: Databento's own answer, not cached
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbols">Instrument symbols</param>
        /// <param name="schema">Databento schema, e.g. <c>cbbo-1m</c></param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The size in bytes</returns>
        Task<long> GetBillableSizeAsync(string dataset, IReadOnlyList<string> symbols, string schema, DateTimeOffset startUtc, DateTimeOffset endUtc, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException("GetBillableSizeAsync is not implemented.");
        }

        /// <summary>
        /// Gets what a query would cost in USD, without downloading it: Databento's own answer, not cached
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbols">Instrument symbols</param>
        /// <param name="schema">Databento schema, e.g. <c>cbbo-1m</c></param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The cost in USD</returns>
        Task<double> GetCostAsync(string dataset, IReadOnlyList<string> symbols, string schema, DateTimeOffset startUtc, DateTimeOffset endUtc, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException("GetCostAsync is not implemented.");
        }

        /// <summary>
        /// Resolves symbols from one symbology type to another over a date range: Databento's own answer, not cached
        /// </summary>
        /// <param name="request">What to resolve: dataset, symbols, symbol types and dates</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>Each symbol's mappings, and the symbols not found</returns>
        Task<SymbologyResolution> ResolveSymbolsAsync(SymbologyRequest request, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException("ResolveSymbolsAsync is not implemented.");
        }
    }
}
