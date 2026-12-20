using System;
using System.Collections.Generic;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// Picks the hours the query passes of an order-book schema read, among the 24 UTC hours of the symbol-days given, the same ones for the same seed. An hour holding no record
    /// is a read too, as a caller asking for it makes one.
    /// </summary>
    internal static class HourPicks
    {
        /// <summary>
        /// Picks hours at random: a symbol-day, then an hour of it, each as likely as any other
        /// </summary>
        public static List<SymbolHour> PickRandom(IReadOnlyList<SymbolDay> symbolDays, int count, int seed)
        {
            Random random = new(seed);
            List<SymbolHour> picked = new(count);
            while(picked.Count < count)
            {
                SymbolDay symbolDay = symbolDays[random.Next(symbolDays.Count)];
                picked.Add(new SymbolHour(symbolDay, symbolDay.Day.AddHours(random.Next(24))));
            }

            return picked;
        }

        /// <summary>
        /// Picks runs of consecutive hours, as a caller streaming a stretch of a day reads it: each from an hour picked at random through the last hour of its day
        /// </summary>
        public static List<SymbolHour> PickSequential(IReadOnlyList<SymbolDay> symbolDays, int count, int seed)
        {
            Random random = new(seed);
            List<SymbolHour> picked = new(count);
            while(picked.Count < count)
            {
                SymbolDay symbolDay = symbolDays[random.Next(symbolDays.Count)];
                for(int hour = random.Next(24); hour < 24 && picked.Count < count; ++hour)
                {
                    picked.Add(new SymbolHour(symbolDay, symbolDay.Day.AddHours(hour)));
                }
            }

            return picked;
        }
    }
}
