using System;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// One symbol's UTC day of one dataset and schema: what one query reads
    /// </summary>
    /// <param name="Dataset">Databento dataset, e.g. <c>OPRA.PILLAR</c></param>
    /// <param name="Schema">Databento schema, e.g. <c>cbbo-1m</c></param>
    /// <param name="Symbol">Databento raw symbol</param>
    /// <param name="Day">UTC day</param>
    internal sealed record SymbolDay(string Dataset, string Schema, string Symbol, DateTime Day);
}
