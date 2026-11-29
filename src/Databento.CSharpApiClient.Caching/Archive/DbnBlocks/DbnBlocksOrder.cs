using System;

namespace Databento.CSharpApiClient.Caching.Archive.DbnBlocks
{
    /// <summary>
    /// The order a DBN blocks archive file holds its symbol-days in. A read finds its day through the index whatever the order, so the order only
    /// decides which days sit next to each other on disk, and what the operating system reads ahead with a day.
    /// </summary>
    internal enum DbnBlocksOrder : byte
    {
        /// <summary>
        /// A day's symbols together, each day in turn: suits reading every contract of a day.
        /// </summary>
        ByDayThenSymbol = 1,

        /// <summary>
        /// A symbol's days together, each symbol in turn: suits reading one contract over time.
        /// </summary>
        BySymbolThenDay = 2,
    }

    /// <summary>
    /// Compares symbol-days in a <see cref="DbnBlocksOrder"/>
    /// </summary>
    internal static class DbnBlocksOrders
    {
        /// <summary>
        /// Tells whether an order is one this build knows
        /// </summary>
        public static bool IsKnown(DbnBlocksOrder order)
        {
            return order == DbnBlocksOrder.ByDayThenSymbol || order == DbnBlocksOrder.BySymbolThenDay;
        }

        /// <summary>
        /// Compares two symbol-days in an order, symbols by ordinal
        /// </summary>
        /// <returns>Below zero when the first comes first, zero when they are the same symbol-day</returns>
        public static int Compare(DbnBlocksOrder order, string symbol, int day, string otherSymbol, int otherDay)
        {
            int bySymbol = string.CompareOrdinal(symbol, otherSymbol);
            int byDay = day.CompareTo(otherDay);
            return order switch
            {
                DbnBlocksOrder.ByDayThenSymbol => byDay != 0 ? byDay : bySymbol,
                DbnBlocksOrder.BySymbolThenDay => bySymbol != 0 ? bySymbol : byDay,
                _ => throw new ArgumentOutOfRangeException(nameof(order), order, "No such order."),
            };
        }
    }
}
