using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.DataModel;

namespace Databento.CSharpApiClient.Caching.Client
{
    /// <summary>
    /// A Databento schema as the cached client serves it: its day files, which also read batch files, the timestamp Databento filters a range on, which also decides a record's UTC day,
    /// and its download call. Records are held as the client's DBN record type.
    /// </summary>
    /// <typeparam name="TSource">Record interface the calls return</typeparam>
    /// <typeparam name="TRecord">DBN record type, which day files and archive reads give and downloads are turned into</typeparam>
    internal sealed class CachedSchema<TSource, TRecord> : ICachedSchema
        where TSource : class, IRecord
        where TRecord : class, TSource
    {
        public CachedSchema(
            DayFileFormat<TSource, TRecord> format,
            Action<TRecord, string> setSymbol,
            Func<DatabentoHistoricalClient, RangeRequest, Task<TRecord[]>> download,
            Func<DatabentoHistoricalClient, RangeRequest, IAsyncEnumerable<TRecord>> stream = null)
        {
            this.Format = format;
            this.SetSymbol = setSymbol;
            this.Download = download;
            this.Stream = stream;
        }

        /// <summary>
        /// Gets Databento's name of the schema, e.g. <c>cbbo-1m</c>, which its folder carries.
        /// </summary>
        public string Name => this.Format.Schema;

        public bool Streams => this.Stream != null;

        /// <summary>
        /// Gets the schema's day files.
        /// </summary>
        public DayFileFormat<TSource, TRecord> Format { get; }

        /// <summary>
        /// Gets the setter of a record's symbol, for batch records that carry none and are mapped through the symbology lookup.
        /// </summary>
        public Action<TRecord, string> SetSymbol { get; }

        /// <summary>
        /// Gets the download of a range as DBN records.
        /// </summary>
        public Func<DatabentoHistoricalClient, RangeRequest, Task<TRecord[]>> Download { get; }

        /// <summary>
        /// Gets the download of one symbol's range as DBN records streamed as they are decoded, or <c>null</c> for a schema the cached client serves as arrays only.
        /// </summary>
        public Func<DatabentoHistoricalClient, RangeRequest, IAsyncEnumerable<TRecord>> Stream { get; }

        public Task<BatchCounts> IngestAsync(BatchIngestion ingestion, BatchFolder folder, Action onFileRead, CancellationToken cancellationToken)
        {
            return ingestion.IngestAsync(this, folder, onFileRead, cancellationToken);
        }

        public Task<bool> ContainsAsync(SymbolDayStore store, CacheMonthFolder folder, string symbol, DateTime day, bool strict, CancellationToken cancellationToken)
        {
            return store.ContainsAsync(this, folder, symbol, day, strict);
        }

        public Task<EnsureCachedReport> EnsureCachedAsync(
            CachedTimeseries timeseries,
            string dataset,
            IReadOnlyList<string> symbols,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            IProgress<EnsureCachedProgress> progress,
            CancellationToken cancellationToken)
        {
            return timeseries.EnsureCachedAsync(this, dataset, symbols, startUtc, endUtc, progress, cancellationToken);
        }
    }
}
