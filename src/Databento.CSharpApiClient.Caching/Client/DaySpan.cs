using System;

namespace Databento.CSharpApiClient.Caching.Client
{
    /// <summary>
    /// The first and last UTC day of a span, both included
    /// </summary>
    internal readonly record struct DaySpan(DateTime First, DateTime Last);
}
