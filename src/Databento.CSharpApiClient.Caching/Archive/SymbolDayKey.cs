using System;

namespace Databento.CSharpApiClient.Caching.Archive
{
    /// <summary>
    /// A symbol and a day of the month, as the archive's files, compaction and export key their symbol-days, ordered as the archive index orders them: by symbol (ordinal), then day
    /// </summary>
    internal readonly record struct SymbolDayKey(string Symbol, int Day) : IComparable<SymbolDayKey>
    {
        /// <inheritdoc/>
        public int CompareTo(SymbolDayKey other)
        {
            int bySymbol = string.CompareOrdinal(this.Symbol, other.Symbol);
            return bySymbol != 0 ? bySymbol : this.Day.CompareTo(other.Day);
        }
    }
}
