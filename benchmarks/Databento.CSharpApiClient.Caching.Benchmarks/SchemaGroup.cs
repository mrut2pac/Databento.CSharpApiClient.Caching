using System;
using System.Collections.Generic;
using System.Linq;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// The symbol-days of one dataset and schema of a real cache, by day then symbol
    /// </summary>
    internal sealed class SchemaGroup
    {
        public SchemaGroup(string dataset, string schema, IReadOnlyList<SymbolDay> symbolDays)
        {
            this.Dataset = dataset;
            this.Schema = schema;
            this.SymbolDays = symbolDays;
            this.Days = symbolDays.Select(symbolDay => symbolDay.Day).Distinct().Order().ToArray();
        }

        /// <summary>
        /// Gets the Databento dataset, e.g. <c>OPRA.PILLAR</c>.
        /// </summary>
        public string Dataset { get; }

        /// <summary>
        /// Gets the Databento schema, e.g. <c>cbbo-1m</c>.
        /// </summary>
        public string Schema { get; }

        /// <summary>
        /// Gets the symbol-days, by day, then by symbol in ordinal order.
        /// </summary>
        public IReadOnlyList<SymbolDay> SymbolDays { get; }

        /// <summary>
        /// Gets the UTC days with at least one symbol-day, in order.
        /// </summary>
        public IReadOnlyList<DateTime> Days { get; }
    }
}
