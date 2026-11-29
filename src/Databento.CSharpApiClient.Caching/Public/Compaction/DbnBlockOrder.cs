namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// The order a <see cref="ArchiveFormat.DbnBlocks"/> file holds its symbol-days in. A read finds its day through the index whatever the
    /// order, so the order only decides which days sit next to each other on disk, and so what the operating system reads ahead with a day.
    /// </summary>
    public enum DbnBlockOrder
    {
        /// <summary>
        /// A symbol's days together, each symbol in turn: suits reading one contract over consecutive days, as a backtest does.
        /// </summary>
        BySymbolThenDay = 0,

        /// <summary>
        /// A day's symbols together, each day in turn: suits reading every contract of a day.
        /// </summary>
        ByDayThenSymbol = 1,
    }
}
