using System;

using Databento.CSharpApiClient.Caching.Archive.DbnPack;

namespace Databento.CSharpApiClient.Caching.Archive
{
    /// <summary>
    /// Places a symbol-day's records, one after another, in the time slices a DbnPack keeps them in. A record goes into the slice its filter time falls in, or into the slice of the record
    /// before it when that one is later, so the slices stay in order and put one after another give back the day's records as they came; a record of no filter time stays with the record before.
    /// A record before the day goes into its first slice, one after it into its last. Compaction and the order-book day files cut a day by this one rule, so their blocks are the same.
    /// </summary>
    internal sealed class DbnPackSlicer
    {
        /// <summary>
        /// The day's start, in ticks
        /// </summary>
        private readonly long dayStartTicks;

        /// <summary>
        /// A slice's length, in ticks
        /// </summary>
        private readonly long sliceTicks;

        /// <summary>
        /// The day's last slice
        /// </summary>
        private readonly int lastSlice;

        /// <summary>
        /// The slice of the record placed last, -1 before the first
        /// </summary>
        private int currentSlice = -1;

        /// <summary>
        /// Creates a slicer for one symbol-day
        /// </summary>
        /// <param name="date">The UTC day</param>
        /// <param name="sliceLength">How much of the day each slice holds</param>
        public DbnPackSlicer(DateTime date, DbnPackSliceLength sliceLength)
        {
            this.dayStartTicks = date.Date.Ticks;
            this.sliceTicks = DbnPackSliceLengths.GetDuration(sliceLength).Ticks;
            this.lastSlice = DbnPackSliceLengths.GetSliceCount(sliceLength) - 1;
        }

        /// <summary>
        /// Places the next record of the day
        /// </summary>
        /// <param name="filterTime">The record's filter time, <c>ts_recv</c> or <c>ts_event</c>, or <c>null</c> for none</param>
        /// <param name="isOfEarlierSlice">Whether the record's filter time belongs to an earlier slice than the one it goes into, so the slice says it holds an earlier record</param>
        /// <returns>The slice the record goes into, never before the previous record's</returns>
        public int Place(DateTime? filterTime, out bool isOfEarlierSlice)
        {
            int naturalSlice = !filterTime.HasValue ? int.MinValue
                : filterTime.Value.Ticks < this.dayStartTicks ? -1
                : (int)Math.Min((filterTime.Value.Ticks - this.dayStartTicks) / this.sliceTicks, this.lastSlice);
            this.currentSlice = Math.Max(Math.Max(this.currentSlice, 0), naturalSlice);
            isOfEarlierSlice = filterTime.HasValue && naturalSlice < this.currentSlice;
            return this.currentSlice;
        }
    }
}
