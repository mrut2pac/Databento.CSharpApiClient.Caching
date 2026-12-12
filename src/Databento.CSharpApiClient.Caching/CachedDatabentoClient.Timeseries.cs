using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Client;
using Databento.CSharpApiClient.DataModel;

namespace Databento.CSharpApiClient.Caching
{
    public sealed partial class CachedDatabentoClient
    {
        /// <summary>
        /// Makes sure the cache holds a range's symbol-days, returning no records: finds the cached ones by day file name and the archive's index, reading no record, and downloads only the others,
        /// saving them as the time-series calls with <see cref="CacheMode.Use"/> do; nothing downloaded is kept in memory once saved.
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="schema">Databento schema the cache holds, e.g. <c>cbbo-1m</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive; its whole UTC day is made sure of</param>
        /// <param name="endUtc">End of the range, exclusive; its whole UTC day is made sure of</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The symbol-days found cached, saved, and still not cached</returns>
        /// <exception cref="ArgumentException">The cache holds no such schema, or a symbol or the range is not one a time-series call takes</exception>
        /// <exception cref="InvalidOperationException">The client is not the cache's <see cref="CacheRole.Owner"/></exception>
        /// <exception cref="Databento.CSharpApiClient.Exceptions.DatabentoHttpException">Databento refused a download; or, with <see cref="AvailableEndRefusal.Throw"/>,
        /// a download was cut at the available end, thrown once the days before it are saved</exception>
        public Task<EnsureCachedReport> EnsureCachedAsync(
            string dataset,
            string schema,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CancellationToken cancellationToken = default)
        {
            return this.EnsureCachedAsync(dataset, schema, symbols, startUtc, endUtc, null, cancellationToken);
        }

        /// <summary>
        /// Makes sure the cache holds a range's symbol-days, returning no records,
        /// as <see cref="EnsureCachedAsync(string, string, IReadOnlyList{string}, DateTimeOffset, DateTimeOffset, CancellationToken)"/> does, telling where it is: once the cache is searched,
        /// and again as each download's symbol-days are done, by the symbol-days to download
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="schema">Databento schema the cache holds, e.g. <c>cbbo-1m</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive; its whole UTC day is made sure of</param>
        /// <param name="endUtc">End of the range, exclusive; its whole UTC day is made sure of</param>
        /// <param name="progress">What is told where the call is; <c>null</c> for nothing. It is told on the call's thread, one report at a time;
        /// a handler that throws loses its report and changes nothing.</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The symbol-days found cached, saved, and still not cached</returns>
        /// <exception cref="ArgumentException">The cache holds no such schema, or a symbol or the range is not one a time-series call takes</exception>
        /// <exception cref="InvalidOperationException">The client is not the cache's <see cref="CacheRole.Owner"/></exception>
        /// <exception cref="Databento.CSharpApiClient.Exceptions.DatabentoHttpException">Databento refused a download; or, with <see cref="AvailableEndRefusal.Throw"/>,
        /// a download was cut at the available end, thrown once the days before it are saved</exception>
        public Task<EnsureCachedReport> EnsureCachedAsync(
            string dataset,
            string schema,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            IProgress<EnsureCachedProgress> progress,
            CancellationToken cancellationToken = default)
        {
            if(!CachedSchemas.TryGet(schema, out ICachedSchema cachedSchema))
            {
                throw new ArgumentException(Invariant($"The cache holds no {schema}; it holds {string.Join(", ", CachedSchemas.Names)}."), nameof(schema));
            }

            return cachedSchema.EnsureCachedAsync(this.timeseries, dataset, symbols, startUtc, endUtc, progress, cancellationToken);
        }

        /// <summary>
        /// Gets consolidated BBO 1-second snapshots for one symbol, from the cache where it holds them
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbol">Databento raw symbol</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order</returns>
        public Task<ICbboRecord[]> GetCbbo1sAsync(
            string dataset,
            string symbol,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode = CacheMode.Use,
            CancellationToken cancellationToken = default)
        {
            return this.timeseries.GetAsync(CachedSchemas.Cbbo1Sec, dataset, new[] { symbol }, startUtc, endUtc, cacheMode, cancellationToken);
        }

        /// <summary>
        /// Gets consolidated BBO 1-second snapshots for several symbols, from the cache where it holds them; only the symbol-days it does not hold are downloaded
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order</returns>
        public Task<ICbboRecord[]> GetCbbo1sAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode = CacheMode.Use,
            CancellationToken cancellationToken = default)
        {
            return this.timeseries.GetAsync(CachedSchemas.Cbbo1Sec, dataset, symbols, startUtc, endUtc, cacheMode, cancellationToken);
        }

        /// <summary>
        /// Gets consolidated BBO 1-minute snapshots for one symbol, from the cache where it holds them
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbol">Databento raw symbol</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order</returns>
        public Task<ICbboRecord[]> GetCbbo1mAsync(
            string dataset,
            string symbol,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode = CacheMode.Use,
            CancellationToken cancellationToken = default)
        {
            return this.timeseries.GetAsync(CachedSchemas.Cbbo1Min, dataset, new[] { symbol }, startUtc, endUtc, cacheMode, cancellationToken);
        }

        /// <summary>
        /// Gets consolidated BBO 1-minute snapshots for several symbols, from the cache where it holds them; only the symbol-days it does not hold are downloaded
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order</returns>
        public Task<ICbboRecord[]> GetCbbo1mAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode = CacheMode.Use,
            CancellationToken cancellationToken = default)
        {
            return this.timeseries.GetAsync(CachedSchemas.Cbbo1Min, dataset, symbols, startUtc, endUtc, cacheMode, cancellationToken);
        }

        /// <summary>
        /// Gets BBO 1-second snapshots for one symbol, from the cache where it holds them
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbol">Databento raw symbol</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order</returns>
        public Task<IBboRecord[]> GetBbo1sAsync(
            string dataset,
            string symbol,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode = CacheMode.Use,
            CancellationToken cancellationToken = default)
        {
            return this.timeseries.GetAsync(CachedSchemas.Bbo1Sec, dataset, new[] { symbol }, startUtc, endUtc, cacheMode, cancellationToken);
        }

        /// <summary>
        /// Gets BBO 1-second snapshots for several symbols, from the cache where it holds them; only the symbol-days it does not hold are downloaded
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order</returns>
        public Task<IBboRecord[]> GetBbo1sAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode = CacheMode.Use,
            CancellationToken cancellationToken = default)
        {
            return this.timeseries.GetAsync(CachedSchemas.Bbo1Sec, dataset, symbols, startUtc, endUtc, cacheMode, cancellationToken);
        }

        /// <summary>
        /// Gets BBO 1-minute snapshots for one symbol, from the cache where it holds them
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbol">Databento raw symbol</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order</returns>
        public Task<IBboRecord[]> GetBbo1mAsync(
            string dataset,
            string symbol,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode = CacheMode.Use,
            CancellationToken cancellationToken = default)
        {
            return this.timeseries.GetAsync(CachedSchemas.Bbo1Min, dataset, new[] { symbol }, startUtc, endUtc, cacheMode, cancellationToken);
        }

        /// <summary>
        /// Gets BBO 1-minute snapshots for several symbols, from the cache where it holds them; only the symbol-days it does not hold are downloaded
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order</returns>
        public Task<IBboRecord[]> GetBbo1mAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode = CacheMode.Use,
            CancellationToken cancellationToken = default)
        {
            return this.timeseries.GetAsync(CachedSchemas.Bbo1Min, dataset, symbols, startUtc, endUtc, cacheMode, cancellationToken);
        }

        /// <summary>
        /// Gets trades with the consolidated BBO at each trade (tcbbo) for one symbol, from the cache where it holds them
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbol">Databento raw symbol</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order</returns>
        public Task<ITcbboRecord[]> GetTcbboAsync(
            string dataset,
            string symbol,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode = CacheMode.Use,
            CancellationToken cancellationToken = default)
        {
            return this.timeseries.GetAsync(CachedSchemas.Tcbbo, dataset, new[] { symbol }, startUtc, endUtc, cacheMode, cancellationToken);
        }

        /// <summary>
        /// Gets trades with the consolidated BBO at each trade (tcbbo) for several symbols, from the cache where it holds them; only the symbol-days it does not hold are downloaded
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order</returns>
        public Task<ITcbboRecord[]> GetTcbboAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode = CacheMode.Use,
            CancellationToken cancellationToken = default)
        {
            return this.timeseries.GetAsync(CachedSchemas.Tcbbo, dataset, symbols, startUtc, endUtc, cacheMode, cancellationToken);
        }

        /// <summary>
        /// Gets trades for one symbol, from the cache where it holds them
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbol">Databento raw symbol</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order</returns>
        public Task<ITradeRecord[]> GetTradesAsync(
            string dataset,
            string symbol,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode = CacheMode.Use,
            CancellationToken cancellationToken = default)
        {
            return this.timeseries.GetAsync(CachedSchemas.Trades, dataset, new[] { symbol }, startUtc, endUtc, cacheMode, cancellationToken);
        }

        /// <summary>
        /// Gets trades for several symbols, from the cache where it holds them; only the symbol-days it does not hold are downloaded
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order</returns>
        public Task<ITradeRecord[]> GetTradesAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode = CacheMode.Use,
            CancellationToken cancellationToken = default)
        {
            return this.timeseries.GetAsync(CachedSchemas.Trades, dataset, symbols, startUtc, endUtc, cacheMode, cancellationToken);
        }

        /// <summary>
        /// Gets 1-second OHLCV bars for one symbol, from the cache where it holds them
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbol">Databento raw symbol</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order</returns>
        public Task<IOhlcvRecord[]> GetOhlcv1sAsync(
            string dataset,
            string symbol,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode = CacheMode.Use,
            CancellationToken cancellationToken = default)
        {
            return this.timeseries.GetAsync(CachedSchemas.Ohlcv1Sec, dataset, new[] { symbol }, startUtc, endUtc, cacheMode, cancellationToken);
        }

        /// <summary>
        /// Gets 1-second OHLCV bars for several symbols, from the cache where it holds them; only the symbol-days it does not hold are downloaded
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order</returns>
        public Task<IOhlcvRecord[]> GetOhlcv1sAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode = CacheMode.Use,
            CancellationToken cancellationToken = default)
        {
            return this.timeseries.GetAsync(CachedSchemas.Ohlcv1Sec, dataset, symbols, startUtc, endUtc, cacheMode, cancellationToken);
        }

        /// <summary>
        /// Gets 1-minute OHLCV bars for one symbol, from the cache where it holds them
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbol">Databento raw symbol</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order</returns>
        public Task<IOhlcvRecord[]> GetOhlcv1mAsync(
            string dataset,
            string symbol,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode = CacheMode.Use,
            CancellationToken cancellationToken = default)
        {
            return this.timeseries.GetAsync(CachedSchemas.Ohlcv1Min, dataset, new[] { symbol }, startUtc, endUtc, cacheMode, cancellationToken);
        }

        /// <summary>
        /// Gets 1-minute OHLCV bars for several symbols, from the cache where it holds them; only the symbol-days it does not hold are downloaded
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order</returns>
        public Task<IOhlcvRecord[]> GetOhlcv1mAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode = CacheMode.Use,
            CancellationToken cancellationToken = default)
        {
            return this.timeseries.GetAsync(CachedSchemas.Ohlcv1Min, dataset, symbols, startUtc, endUtc, cacheMode, cancellationToken);
        }

        /// <summary>
        /// Gets 1-hour OHLCV bars for one symbol, from the cache where it holds them
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbol">Databento raw symbol</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order</returns>
        public Task<IOhlcvRecord[]> GetOhlcv1hAsync(
            string dataset,
            string symbol,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode = CacheMode.Use,
            CancellationToken cancellationToken = default)
        {
            return this.timeseries.GetAsync(CachedSchemas.Ohlcv1Hour, dataset, new[] { symbol }, startUtc, endUtc, cacheMode, cancellationToken);
        }

        /// <summary>
        /// Gets 1-hour OHLCV bars for several symbols, from the cache where it holds them; only the symbol-days it does not hold are downloaded
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order</returns>
        public Task<IOhlcvRecord[]> GetOhlcv1hAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode = CacheMode.Use,
            CancellationToken cancellationToken = default)
        {
            return this.timeseries.GetAsync(CachedSchemas.Ohlcv1Hour, dataset, symbols, startUtc, endUtc, cacheMode, cancellationToken);
        }

        /// <summary>
        /// Gets daily OHLCV bars for one symbol, from the cache where it holds them
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbol">Databento raw symbol</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order</returns>
        public Task<IOhlcvRecord[]> GetOhlcv1dAsync(
            string dataset,
            string symbol,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode = CacheMode.Use,
            CancellationToken cancellationToken = default)
        {
            return this.timeseries.GetAsync(CachedSchemas.Ohlcv1Day, dataset, new[] { symbol }, startUtc, endUtc, cacheMode, cancellationToken);
        }

        /// <summary>
        /// Gets daily OHLCV bars for several symbols, from the cache where it holds them; only the symbol-days it does not hold are downloaded
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order</returns>
        public Task<IOhlcvRecord[]> GetOhlcv1dAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode = CacheMode.Use,
            CancellationToken cancellationToken = default)
        {
            return this.timeseries.GetAsync(CachedSchemas.Ohlcv1Day, dataset, symbols, startUtc, endUtc, cacheMode, cancellationToken);
        }

        /// <summary>
        /// Gets statistics for one symbol, from the cache where it holds them
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbol">Databento raw symbol</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order</returns>
        public Task<IStatisticsRecord[]> GetStatisticsAsync(
            string dataset,
            string symbol,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode = CacheMode.Use,
            CancellationToken cancellationToken = default)
        {
            return this.timeseries.GetAsync(CachedSchemas.Statistics, dataset, new[] { symbol }, startUtc, endUtc, cacheMode, cancellationToken);
        }

        /// <summary>
        /// Gets statistics for several symbols, from the cache where it holds them; only the symbol-days it does not hold are downloaded
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order</returns>
        public Task<IStatisticsRecord[]> GetStatisticsAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode = CacheMode.Use,
            CancellationToken cancellationToken = default)
        {
            return this.timeseries.GetAsync(CachedSchemas.Statistics, dataset, symbols, startUtc, endUtc, cacheMode, cancellationToken);
        }

        /// <summary>
        /// Gets trades, each with the venue's best bid and offer just before it, for one symbol, from the cache where it holds them
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>XNAS.ITCH</c></param>
        /// <param name="symbol">Databento raw symbol</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order</returns>
        public Task<ITbboRecord[]> GetTbboAsync(
            string dataset,
            string symbol,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode = CacheMode.Use,
            CancellationToken cancellationToken = default)
        {
            return this.timeseries.GetAsync(CachedSchemas.Tbbo, dataset, new[] { symbol }, startUtc, endUtc, cacheMode, cancellationToken);
        }

        /// <summary>
        /// Gets trades, each with the venue's best bid and offer just before it, for several symbols, from the cache where it holds them; only the symbol-days it does not hold are downloaded
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>XNAS.ITCH</c></param>
        /// <param name="symbols">Databento raw symbols</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order</returns>
        public Task<ITbboRecord[]> GetTbboAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode = CacheMode.Use,
            CancellationToken cancellationToken = default)
        {
            return this.timeseries.GetAsync(CachedSchemas.Tbbo, dataset, symbols, startUtc, endUtc, cacheMode, cancellationToken);
        }

        /// <summary>
        /// Gets auction imbalances for one symbol, from the cache where it holds them
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>XNAS.ITCH</c></param>
        /// <param name="symbol">Databento raw symbol</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order</returns>
        public Task<IImbalanceRecord[]> GetImbalanceAsync(
            string dataset,
            string symbol,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode = CacheMode.Use,
            CancellationToken cancellationToken = default)
        {
            return this.timeseries.GetAsync(CachedSchemas.Imbalance, dataset, new[] { symbol }, startUtc, endUtc, cacheMode, cancellationToken);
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
        /// <returns>The range's records, in time order</returns>
        public Task<IImbalanceRecord[]> GetImbalanceAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode = CacheMode.Use,
            CancellationToken cancellationToken = default)
        {
            return this.timeseries.GetAsync(CachedSchemas.Imbalance, dataset, symbols, startUtc, endUtc, cacheMode, cancellationToken);
        }

        /// <summary>
        /// Gets trading status changes, such as halts, for one symbol, from the cache where it holds them
        /// </summary>
        /// <param name="dataset">Databento dataset, e.g. <c>XNAS.ITCH</c></param>
        /// <param name="symbol">Databento raw symbol</param>
        /// <param name="startUtc">Start of the range, inclusive</param>
        /// <param name="endUtc">End of the range, exclusive</param>
        /// <param name="cacheMode">Which caches are read</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The range's records, in time order</returns>
        public Task<IStatusRecord[]> GetStatusAsync(
            string dataset,
            string symbol,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode = CacheMode.Use,
            CancellationToken cancellationToken = default)
        {
            return this.timeseries.GetAsync(CachedSchemas.Status, dataset, new[] { symbol }, startUtc, endUtc, cacheMode, cancellationToken);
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
        /// <returns>The range's records, in time order</returns>
        public Task<IStatusRecord[]> GetStatusAsync(
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            CacheMode cacheMode = CacheMode.Use,
            CancellationToken cancellationToken = default)
        {
            return this.timeseries.GetAsync(CachedSchemas.Status, dataset, symbols, startUtc, endUtc, cacheMode, cancellationToken);
        }
    }
}
