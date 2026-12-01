using System;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// One dataset and schema an import listed in the reference, saved with the import's result so a report describes the data the run read,
    /// whatever the reference holds by the time it is written
    /// </summary>
    internal sealed class ImportedSchema
    {
        /// <summary>
        /// Gets or sets the Databento dataset, e.g. <c>OPRA.PILLAR</c>.
        /// </summary>
        public string Dataset { get; set; }

        /// <summary>
        /// Gets or sets the Databento schema, e.g. <c>cbbo-1m</c>.
        /// </summary>
        public string Schema { get; set; }

        /// <summary>
        /// Gets or sets the symbol-days listed, one day file each.
        /// </summary>
        public int SymbolDays { get; set; }

        /// <summary>
        /// Gets or sets the UTC days with at least one symbol-day.
        /// </summary>
        public int Days { get; set; }

        /// <summary>
        /// Gets or sets the first UTC day listed.
        /// </summary>
        public DateTime FirstDay { get; set; }

        /// <summary>
        /// Gets or sets the last UTC day listed.
        /// </summary>
        public DateTime LastDay { get; set; }
    }
}
