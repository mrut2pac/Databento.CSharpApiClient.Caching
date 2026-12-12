// Ignore Spelling: dbn

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive.Columns;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;

namespace Databento.CSharpApiClient.Caching.UnitTests.Client
{
    /// <summary>
    /// Writes a DBN v2 stream of a schema's records through the client's <see cref="DbnWriter"/>, as Databento answers a DBN request: its metadata maps each requested raw symbol to an instrument id
    /// of its own over the request's days, and each record carries its symbol's instrument id; a record of a symbol not asked for carries an id the metadata does not map
    /// </summary>
    internal static class FakeDbnStream
    {
        public static byte[] Build(FakeRequest request, string schema, IReadOnlyList<IRecord> records)
        {
            return Build(request.Fields["dataset"], schema, request.Symbols, request.StartUtc, request.EndUtc, records);
        }

        /// <summary>
        /// Writes the DBN of a request for the symbols over the range, as Databento answers it or as a batch job's data file holds it
        /// </summary>
        public static byte[] Build(string dataset, string schema, string[] symbols, DateTimeOffset startUtc, DateTimeOffset endUtc, IReadOnlyList<IRecord> records)
        {
            DbnQuery query = new(dataset, symbols, startUtc, endUtc);
            return schema switch
            {
                Schema.ConsolidatedBBO1Sec => Build(DayFileFormats.Cbbo1Sec, query, records),
                Schema.ConsolidatedBBO1Min => Build(DayFileFormats.Cbbo1Min, query, records),
                Schema.Bbo1Sec => Build(DayFileFormats.Bbo1Sec, query, records),
                Schema.Bbo1Min => Build(DayFileFormats.Bbo1Min, query, records),
                Schema.Tcbbo => Build(DayFileFormats.Tcbbo, query, records),
                Schema.Trades => Build(DayFileFormats.Trades, query, records),
                Schema.Mbo => Build(DayFileFormats.Mbo, query, records),
                Schema.Mbp1 => Build(DayFileFormats.Mbp1, query, records),
                Schema.Mbp10 => Build(DayFileFormats.Mbp10, query, records),
                Schema.Ohlcv1Sec => Build(DayFileFormats.Ohlcv1Sec, query, records),
                Schema.Ohlcv1Min => Build(DayFileFormats.Ohlcv1Min, query, records),
                Schema.Ohlcv1Hour => Build(DayFileFormats.Ohlcv1Hour, query, records),
                Schema.Ohlcv1Day => Build(DayFileFormats.Ohlcv1Day, query, records),
                Schema.Statistics => Build(DayFileFormats.Statistics, query, records),
                Schema.Tbbo => Build(DayFileFormats.Tbbo, query, records),
                Schema.Imbalance => Build(DayFileFormats.Imbalance, query, records),
                Schema.Status => Build(DayFileFormats.Status, query, records),
                _ => throw new ArgumentOutOfRangeException(nameof(schema), schema, "No DBN for this schema."),
            };
        }

        private static byte[] Build<TSource, TRecord>(DayFileFormat<TSource, TRecord> format, DbnQuery query, IReadOnlyList<IRecord> records)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            string[] symbols = query.Symbols;
            Dictionary<string, uint> instrumentIds = symbols.Select((symbol, i) => new KeyValuePair<string, uint>(symbol, (uint)(1001 + i)))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            DateTime firstDay = query.StartUtc.UtcDateTime.Date;
            DateTime endDay = query.EndUtc.UtcDateTime.AddTicks(-1).Date.AddDays(1);
            DbnMetadata metadata = new()
            {
                Version = 2,
                Dataset = query.Dataset,
                Schema = format.DbnSchema,
                Start = query.StartUtc,
                End = query.EndUtc,
                STypeIn = DbnSType.RawSymbol,
                STypeOut = DbnSType.InstrumentId,
                Symbols = symbols.ToList(),
                Mappings = symbols.Select(symbol => new DbnSymbolMapping
                {
                    RawSymbol = symbol,
                    Intervals = new List<DbnMappingInterval>
                    {
                        new()
                        {
                            StartDate = ToYyyyMmDd(firstDay),
                            EndDate = ToYyyyMmDd(endDay),
                            Symbol = Invariant($"{instrumentIds[symbol]}"),
                        },
                    },
                }).ToList(),
            };

            // a copy of each record, so the fake's own keeps its instrument id
            TRecord[] converted = records.Select(record =>
            {
                TRecord copy = format.RecordSchema.CreateRecord(record.Symbol);
                foreach(ArchiveColumn<TSource, TRecord> column in format.RecordSchema.Columns)
                {
                    column.Copy((TSource)record, copy);
                }

                typeof(TRecord).GetProperty(nameof(IRecord.InstrumentId)).SetValue(copy, instrumentIds.GetValueOrDefault(record.Symbol, 9999u));
                return copy;
            }).ToArray();

            using(MemoryStream stream = new())
            {
                format.WriteDbn(stream, metadata, ToAsyncEnumerable(converted), default).GetAwaiter().GetResult();
                return stream.ToArray();
            }
        }

        private static async IAsyncEnumerable<TRecord> ToAsyncEnumerable<TRecord>(IEnumerable<TRecord> records)
        {
            foreach(TRecord record in records)
            {
                yield return record;
            }

            await Task.CompletedTask;
        }

        private static uint ToYyyyMmDd(DateTime date)
        {
            return (uint)((date.Year * 10000) + (date.Month * 100) + date.Day);
        }

        /// <summary>
        /// What a DBN stream answers: its dataset, symbols and range
        /// </summary>
        private sealed record DbnQuery(string Dataset, string[] Symbols, DateTimeOffset StartUtc, DateTimeOffset EndUtc);
    }
}
