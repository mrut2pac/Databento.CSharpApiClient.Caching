namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// How an export folds its files into Hive partition folders, which DuckDB and Spark read as a partitioned table
    /// </summary>
    public enum ExportPartitioning
    {
        /// <summary>
        /// A folder per month, <c>month=2025-03</c>, holding a file per group: suits thin groups, whose days would make many tiny files.
        /// </summary>
        Month = 0,

        /// <summary>
        /// A folder per day of the cache, <c>day=2025-03-06</c>, holding a file per group: suits dense groups read a day at a time.
        /// </summary>
        Day = 1,
    }
}
