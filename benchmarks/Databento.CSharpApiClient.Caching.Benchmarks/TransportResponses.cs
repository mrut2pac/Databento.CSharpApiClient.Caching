using System;
using System.Collections.Generic;
using System.Linq;

using Databento.CSharpApiClient.DataModel;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// A kind of historical request the transport step sends, and the responses picked for it, each the symbol-days it holds
    /// </summary>
    /// <param name="Name"><c>hour</c>, one whole UTC hour of a symbol's day; <c>day</c>, one symbol's day; <c>month</c>, one symbol's days of a month;
    /// or <c>chain</c>, every contract of an option root on a day</param>
    /// <param name="Responses">The responses, each its symbol-days: in day order for a month, in symbol order for a chain</param>
    internal sealed record TransportShape(string Name, IReadOnlyList<IReadOnlyList<SymbolDay>> Responses);

    /// <summary>
    /// Picks the responses the transport step measures from a dataset and schema of a real cache, at random but the same ones for the same seed
    /// </summary>
    internal static class TransportResponses
    {
        /// <summary>
        /// The length of an option's symbol as OPRA gives it: the root padded to 6 characters, the expiration as <c>yyMMdd</c>, <c>C</c> or <c>P</c>, and the strike in thousandths in 8 digits
        /// </summary>
        private const int OptionSymbolLength = 21;

        /// <summary>
        /// The characters of an option's symbol that hold its root, padded with spaces
        /// </summary>
        private const int OptionRootLength = 6;

        /// <summary>
        /// Where an option's symbol says whether it is a call or a put
        /// </summary>
        private const int OptionRightAt = 12;

        /// <summary>
        /// The schemas whose chains are measured: those of one record a fixed interval of a minute or longer, as a chain's day of a 1-second or a tick schema is gigabytes,
        /// more than one response holds in memory
        /// </summary>
        private static readonly HashSet<string> ChainSchemas = new(StringComparer.Ordinal)
        {
            Schema.ConsolidatedBBO1Min,
            Schema.Bbo1Min,
            Schema.Ohlcv1Min,
            Schema.Ohlcv1Hour,
            Schema.Ohlcv1Day,
            Schema.OhlcvEod,
        };

        /// <summary>
        /// Picks up to <paramref name="count"/> responses of each shape: a symbol's hour, read as one whole UTC hour of a symbol-day (see <see cref="RecordSchema.ReadTransportHourAsync"/>),
        /// a symbol's day, a symbol's month, and, for options of a schema of a minute or longer, a root's chain on a day
        /// </summary>
        /// <param name="group">The dataset and schema</param>
        /// <param name="count">The most responses of each shape</param>
        /// <param name="seed">The seed of the choice</param>
        public static IReadOnlyList<TransportShape> Pick(SchemaGroup group, int count, int seed)
        {
            ArgumentNullException.ThrowIfNull(group);
            List<TransportShape> shapes = new()
            {
                new TransportShape("hour", PickSome(group.SymbolDays.Select(symbolDay => new[] { symbolDay }).ToArray(), count, seed + 3)),
                new TransportShape("day", PickSome(group.SymbolDays.Select(symbolDay => new[] { symbolDay }).ToArray(), count, seed)),
                new TransportShape(
                    "month",
                    PickSome(
                        group.SymbolDays.GroupBy(symbolDay => new { symbolDay.Symbol, symbolDay.Day.Year, symbolDay.Day.Month })
                            .Select(month => month.OrderBy(symbolDay => symbolDay.Day).ToArray())
                            .ToArray(),
                        count,
                        seed + 1)),
            };

            SymbolDay[] options = group.SymbolDays.Where(symbolDay => IsOption(symbolDay.Symbol)).ToArray();
            if(options.Length > 0 && ChainSchemas.Contains(group.Schema))
            {
                SymbolDay[][] chains = options.GroupBy(symbolDay => new { Root = symbolDay.Symbol.Substring(0, OptionRootLength).TrimEnd(), symbolDay.Day })
                    .Select(chain => chain.OrderBy(symbolDay => symbolDay.Symbol, StringComparer.Ordinal).ToArray())
                    .ToArray();
                shapes.Add(new TransportShape("chain", PickSome(chains, count, seed + 2)));
            }

            return shapes;
        }

        /// <summary>
        /// Tells whether a symbol is an option's as OPRA gives it
        /// </summary>
        private static bool IsOption(string symbol)
        {
            return symbol.Length == OptionSymbolLength
                && (symbol[OptionRightAt] == 'C' || symbol[OptionRightAt] == 'P')
                && symbol.AsSpan(OptionRootLength, OptionRightAt - OptionRootLength).IndexOfAnyExceptInRange('0', '9') < 0
                && symbol.AsSpan(OptionRightAt + 1).IndexOfAnyExceptInRange('0', '9') < 0;
        }

        /// <summary>
        /// Picks up to <paramref name="count"/> of the responses, none twice, the same ones for the same seed
        /// </summary>
        private static IReadOnlyList<IReadOnlyList<SymbolDay>> PickSome(SymbolDay[][] responses, int count, int seed)
        {
            Random random = new(seed);
            random.Shuffle(responses);
            return responses.Take(count).ToArray();
        }
    }
}
