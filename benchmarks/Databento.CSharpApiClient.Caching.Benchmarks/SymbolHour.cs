using System;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// One whole UTC hour of a symbol-day, which a query of an order-book schema reads
    /// </summary>
    /// <param name="SymbolDay">The symbol-day</param>
    /// <param name="StartUtc">The hour's start, on the hour, in the symbol-day's day</param>
    internal sealed record SymbolHour(SymbolDay SymbolDay, DateTime StartUtc)
    {
        /// <summary>
        /// Gets the hour's end, exclusive.
        /// </summary>
        public DateTime EndUtc => this.StartUtc.AddHours(1);
    }
}
