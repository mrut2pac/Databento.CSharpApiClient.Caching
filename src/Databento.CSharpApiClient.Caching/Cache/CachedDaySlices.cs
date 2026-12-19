using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Databento.CSharpApiClient.Caching.Cache
{
    /// <summary>
    /// A cached symbol-day opened for reading a slice at a time: from an order-book day file or the month's archive, whose file stays open until this is disposed.
    /// Opening it has already checked the day is there and readable as far as its index goes; a slice that does not decode throws as it is read.
    /// </summary>
    /// <typeparam name="TRecord">Record type read</typeparam>
    internal sealed class CachedDaySlices<TRecord> : IAsyncDisposable
    {
        private readonly Func<ValueTask> release;

        /// <param name="slices">Each slice's records, in order, read only as they are asked for</param>
        /// <param name="recordCount">The records of the whole day, as its index says</param>
        /// <param name="release">Lets go of the file once the reading is done</param>
        public CachedDaySlices(IAsyncEnumerable<TRecord[]> slices, int recordCount, Func<ValueTask> release)
        {
            this.Slices = slices;
            this.RecordCount = recordCount;
            this.release = release;
        }

        /// <summary>
        /// Gets each slice's records, in order, none empty; read once.
        /// </summary>
        public IAsyncEnumerable<TRecord[]> Slices { get; }

        /// <summary>
        /// Gets the records of the whole day, as its index says.
        /// </summary>
        public int RecordCount { get; }

        /// <summary>
        /// Opens a day cached as empty, which holds no file open
        /// </summary>
        public static CachedDaySlices<TRecord> Empty()
        {
            return new CachedDaySlices<TRecord>(NoSlicesAsync(), 0, () => ValueTask.CompletedTask);
        }

        /// <summary>
        /// Lazily reads one slice's worth of records that are already in memory, as a file kept whole, such as a Parquet file, gives a day
        /// </summary>
        public static async IAsyncEnumerable<TRecord[]> OneSliceAsync(Func<Task<TRecord[]>> read)
        {
            TRecord[] records = await read().ConfigureAwait(false);
            if(records.Length > 0)
            {
                yield return records;
            }
        }

        public ValueTask DisposeAsync()
        {
            return this.release();
        }

        private static async IAsyncEnumerable<TRecord[]> NoSlicesAsync()
        {
            await Task.CompletedTask.ConfigureAwait(false);
            yield break;
        }
    }
}
