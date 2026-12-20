using Databento.CSharpApiClient.DataModel;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// What a stream of an hour read: how many records, and the records themselves when they were kept for a check
    /// </summary>
    /// <param name="Count">The records read</param>
    /// <param name="Records">The records, or <c>null</c> when they were only counted</param>
    internal sealed record StreamedRead(long Count, IRecord[] Records);
}
