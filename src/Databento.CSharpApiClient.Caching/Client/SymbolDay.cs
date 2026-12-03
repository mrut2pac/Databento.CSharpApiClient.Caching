using System;

namespace Databento.CSharpApiClient.Caching.Client
{
    /// <summary>
    /// A symbol and a UTC day
    /// </summary>
    internal readonly record struct SymbolDay(string Symbol, DateTime Day);
}
