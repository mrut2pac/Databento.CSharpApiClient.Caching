using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;

namespace Databento.CSharpApiClient.Caching.Tool.Commands
{
    /// <summary>
    /// Writes cached records as Databento's JSON encoding names their fields, with ISO 8601 times and decimal prices: one JSON object a line, or CSV with a header whose
    /// columns are the JSON fields, the header's fields and each level's numbered, as <c>dbn</c> writes them (<c>bid_px_00</c>)
    /// </summary>
    internal sealed class RecordWriter
    {
        private const string SymbolField = "symbol";

        private const string TsOutField = "ts_out";

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,
        };

        private readonly TextWriter output;

        private readonly bool asCsv;

        private readonly bool mapSymbols;

        private List<string> csvColumns;

        /// <param name="output">Where the records go</param>
        /// <param name="asCsv">Whether CSV is written, else JSON lines</param>
        /// <param name="mapSymbols">Whether each record carries its raw symbol, in a <c>symbol</c> field</param>
        public RecordWriter(TextWriter output, bool asCsv, bool mapSymbols)
        {
            this.output = output;
            this.asCsv = asCsv;
            this.mapSymbols = mapSymbols;
        }

        /// <summary>
        /// Writes one record
        /// </summary>
        /// <exception cref="NotSupportedException">The record is of no schema the cache keeps</exception>
        public void Write(IRecord record)
        {
            JsonObject recordObject = ToJsonObject(record);
            if(!this.mapSymbols)
            {
                recordObject.Remove(SymbolField);
            }

            // the cache keeps no ts_out: Databento sends it only when asked
            recordObject.Remove(TsOutField);
            if(this.asCsv)
            {
                this.WriteCsvRow(Flatten(recordObject));
            }
            else
            {
                this.output.WriteLine(recordObject.ToJsonString());
            }
        }

        private static JsonObject ToJsonObject(IRecord record)
        {
            object jsonRecord = record switch
            {
                CbboRecordDbn cbbo => cbbo.ToJsonRecord(),
                BboRecordDbn bbo => bbo.ToJsonRecord(),
                TcbboRecordDbn tcbbo => tcbbo.ToJsonRecord(),
                TradeRecordDbn trade => trade.ToJsonRecord(),
                OhlcvRecordDbn ohlcv => ohlcv.ToJsonRecord(),
                StatisticsRecordDbn statistics => statistics.ToJsonRecord(),
                TbboRecordDbn tbbo => tbbo.ToJsonRecord(),
                ImbalanceRecordDbn imbalance => imbalance.ToJsonRecord(),
                StatusRecordDbn status => status.ToJsonRecord(),
                _ => throw new NotSupportedException(Invariant($"Records of type {record.GetType().Name} are of no schema the cache keeps.")),
            };
            return JsonSerializer.SerializeToNode(jsonRecord, jsonRecord.GetType(), JsonOptions).AsObject();
        }

        /// <summary>
        /// Flattens a record's JSON: a nested object's fields in its place, each element of an array of objects with its index after each field's name
        /// </summary>
        private static List<KeyValuePair<string, string>> Flatten(JsonObject recordObject)
        {
            List<KeyValuePair<string, string>> fields = new();
            foreach(KeyValuePair<string, JsonNode> field in recordObject)
            {
                if(field.Value is JsonObject nested)
                {
                    fields.AddRange(Flatten(nested));
                }
                else if(field.Value is JsonArray array)
                {
                    for(int i = 0; i < array.Count; i++)
                    {
                        if(array[i] is JsonObject element)
                        {
                            fields.AddRange(Flatten(element).Select(child => new KeyValuePair<string, string>(Invariant($"{child.Key}_{i:00}"), child.Value)));
                        }
                    }
                }
                else
                {
                    fields.Add(new KeyValuePair<string, string>(field.Key, FormatValue(field.Value)));
                }
            }

            return fields;
        }

        private static string FormatValue(JsonNode value)
        {
            if(value == null)
            {
                return string.Empty;
            }

            JsonValue jsonValue = value.AsValue();
            if(jsonValue.TryGetValue(out string text))
            {
                return text;
            }

            return value.ToJsonString();
        }

        private static string QuoteCsv(string value)
        {
            return value.IndexOfAny(new[] { ',', '"', '\n', '\r' }) < 0 ? value : "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        }

        private void WriteCsvRow(List<KeyValuePair<string, string>> fields)
        {
            if(this.csvColumns == null)
            {
                this.csvColumns = fields.Select(field => field.Key).ToList();
                this.output.WriteLine(string.Join(",", this.csvColumns.Select(QuoteCsv)));
            }

            Dictionary<string, string> valueByColumn = new(StringComparer.Ordinal);
            foreach(KeyValuePair<string, string> field in fields)
            {
                valueByColumn[field.Key] = field.Value;
            }

            StringBuilder row = new();
            for(int i = 0; i < this.csvColumns.Count; i++)
            {
                if(i > 0)
                {
                    row.Append(',');
                }

                row.Append(QuoteCsv(valueByColumn.TryGetValue(this.csvColumns[i], out string value) ? value : string.Empty));
            }

            this.output.WriteLine(row.ToString());
        }
    }
}
