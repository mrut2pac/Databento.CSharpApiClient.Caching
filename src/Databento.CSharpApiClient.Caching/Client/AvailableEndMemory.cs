using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Logging;
using Databento.CSharpApiClient.Exceptions;

namespace Databento.CSharpApiClient.Caching.Client
{
    /// <summary>
    /// The available ends read after Databento refused a download as past them, and when each is to be read again: until then later requests are cut at it before they are sent.
    /// Used only without <see cref="CachedDatabentoClientOptions.CheckAvailabilityFirst"/>; one per client.
    /// </summary>
    internal sealed class AvailableEndMemory
    {
        private readonly CachedDatabentoClientOptions options;

        private readonly DatabentoHistoricalJsonClient jsonClient;

        private readonly ConcurrentDictionary<(string Dataset, string Schema), RememberedEnd> ends = new();

        public AvailableEndMemory(CachedDatabentoClientOptions options, DatabentoHistoricalJsonClient jsonClient)
        {
            this.options = options;
            this.jsonClient = jsonClient;
        }

        /// <summary>
        /// Gets the end a request over whole days is sent with: cut at the available end the check found, or else at the one remembered for the schema while it is not due
        /// on the <see cref="CachedDatabentoClientOptions.AvailableEndRefreshInterval"/> grid
        /// </summary>
        public DateTime Cut(string schema, string dataset, DateTime spanEndUtc, DayAvailability dayAvailability, DateTimeOffset nowUtc)
        {
            DateTime? availableEndUtc = dayAvailability?.AvailableEndUtc;
            if(dayAvailability == null && this.ends.TryGetValue((dataset, schema), out RememberedEnd remembered) && nowUtc < remembered.RefreshUtc)
            {
                availableEndUtc = remembered.End;
            }

            return availableEndUtc < spanEndUtc ? availableEndUtc.Value : spanEndUtc;
        }

        /// <summary>
        /// Reads the available end of a dataset's schema and remembers it until the next multiple of <see cref="CachedDatabentoClientOptions.AvailableEndRefreshInterval"/> on the UTC clock after
        /// the read, so one read exactly on a line is used until the next. A failed read is logged; a read the caller cancels throws <see cref="OperationCanceledException"/>.
        /// </summary>
        /// <returns>The end read, or <c>null</c> when the read failed</returns>
        public async Task<DateTime?> ReadAsync(string schema, string dataset, CancellationToken cancellationToken)
        {
            DateTimeOffset readUtc = this.options.Clock.GetUtcNow();
            DateTime availableEndUtc;
            try
            {
                availableEndUtc = await DatasetAvailability.GetAvailableEndAsync(this.jsonClient, dataset, schema, cancellationToken).ConfigureAwait(false);
            }
            catch(Exception ex) when(!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                this.options.Logger.AvailableEndReadFailed(schema, dataset, ex);
                return null;
            }

            long refreshIntervalTicks = this.options.AvailableEndRefreshInterval.Ticks;
            DateTimeOffset refreshUtc = new(((readUtc.UtcTicks / refreshIntervalTicks) + 1) * refreshIntervalTicks, TimeSpan.Zero);
            this.ends[(dataset, schema)] = new RememberedEnd(availableEndUtc, refreshUtc);
            this.options.Logger.AvailableEndRemembered(schema, dataset, availableEndUtc, refreshUtc.UtcDateTime);
            return availableEndUtc;
        }

        /// <summary>
        /// Creates the refusal Databento would make of a request past a remembered available end, which the request was cut at instead of sent:
        /// a 422 <c>data_start_after_available_end</c> when it starts at or past the end, else <c>data_end_after_available_end</c>
        /// </summary>
        public static DatabentoHttpException CreatePastEndRefusal(string schema, string dataset, DateTime startUtc, DateTime endUtc, DateTime availableEndUtc)
        {
            bool startsPastIt = startUtc >= availableEndUtc;
            string pastIt = startsPastIt ? "starts at or past" : "ends past";
            string message = Invariant(
                $"The request for {schema} of {dataset} from {startUtc:O} to {endUtc:O} {pastIt} the available end {availableEndUtc:O} the cache remembers, so it was cut at it");
            return new DatabentoHttpException(422, message, startsPastIt ? "data_start_after_available_end" : "data_end_after_available_end");
        }

        /// <summary>
        /// An available end read, and when it is to be read again
        /// </summary>
        private readonly record struct RememberedEnd(DateTime End, DateTimeOffset RefreshUtc);
    }
}
