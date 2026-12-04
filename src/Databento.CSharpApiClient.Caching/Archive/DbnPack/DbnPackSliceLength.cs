using System;

namespace Databento.CSharpApiClient.Caching.Archive.DbnPack
{
    /// <summary>
    /// How much of a UTC day each slice block of a <c>DBNPK02</c> file holds, stored as one byte of its index.
    /// Slices are numbered from 00:00 UTC.
    /// </summary>
    internal enum DbnPackSliceLength : byte
    {
        /// <summary>
        /// The whole day, one block, for schemas whose day is small.
        /// </summary>
        Day = 1,

        /// <summary>
        /// An hour, 24 slices a day.
        /// </summary>
        Hour = 2,

        /// <summary>
        /// Thirty minutes, 48 slices a day.
        /// </summary>
        ThirtyMinutes = 3,

        /// <summary>
        /// Fifteen minutes, 96 slices a day, for the 1-second schemas: cbbo-1s, bbo-1s and ohlcv-1s.
        /// </summary>
        FifteenMinutes = 4,
    }

    /// <summary>
    /// The durations and slice counts of each <see cref="DbnPackSliceLength"/>
    /// </summary>
    internal static class DbnPackSliceLengths
    {
        /// <summary>
        /// Tells whether a slice length is one this build knows
        /// </summary>
        public static bool IsKnown(DbnPackSliceLength sliceLength)
        {
            return sliceLength >= DbnPackSliceLength.Day && sliceLength <= DbnPackSliceLength.FifteenMinutes;
        }

        /// <summary>
        /// Gets how long a slice is
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">No such slice length</exception>
        public static TimeSpan GetDuration(DbnPackSliceLength sliceLength)
        {
            return sliceLength switch
            {
                DbnPackSliceLength.Day => TimeSpan.FromDays(1),
                DbnPackSliceLength.Hour => TimeSpan.FromHours(1),
                DbnPackSliceLength.ThirtyMinutes => TimeSpan.FromMinutes(30),
                DbnPackSliceLength.FifteenMinutes => TimeSpan.FromMinutes(15),
                _ => throw new ArgumentOutOfRangeException(nameof(sliceLength), sliceLength, "No such slice length."),
            };
        }

        /// <summary>
        /// Gets how many slices a day has
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">No such slice length</exception>
        public static int GetSliceCount(DbnPackSliceLength sliceLength)
        {
            return (int)(TimeSpan.TicksPerDay / GetDuration(sliceLength).Ticks);
        }
    }
}
