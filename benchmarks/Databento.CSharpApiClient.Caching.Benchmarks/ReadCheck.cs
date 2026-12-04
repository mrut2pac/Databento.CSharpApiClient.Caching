using System;
using System.Reflection;

using Databento.CSharpApiClient.DataModel;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// Checks the records a query read against the ones it should have, value by value, so a fast wrong answer cannot pass
    /// </summary>
    internal static class ReadCheck
    {
        /// <summary>
        /// Compares the records read with the expected ones: their count, then every value of the schema's record interface. The symbol must be the one asked for or none,
        /// as a day file of a download without <c>map_symbols</c> holds none and the archive sets it.
        /// </summary>
        /// <returns><c>null</c> when they match, else the first difference, naming the symbol-day, the record and the field</returns>
        public static string Compare(IRecord[] read, IRecord[] expected, RecordSchema schema, SymbolDay symbolDay)
        {
            string label = Invariant($"{symbolDay.Dataset} {symbolDay.Schema} {symbolDay.Symbol} {symbolDay.Day:yyyy-MM-dd}");
            if(read.Length != expected.Length)
            {
                return Invariant($"{label}: {read.Length} records read, {expected.Length} expected");
            }

            for(int index = 0; index < read.Length; ++index)
            {
                if(!schema.RecordInterface.IsInstanceOfType(read[index]) || !schema.RecordInterface.IsInstanceOfType(expected[index]))
                {
                    return Invariant($"{label}: record {index} is a {read[index].GetType().Name}, {expected[index].GetType().Name} expected, both {schema.RecordInterface.Name}");
                }

                if(read[index].Symbol != null && !string.Equals(read[index].Symbol, symbolDay.Symbol, StringComparison.Ordinal))
                {
                    return Invariant($"{label}: record {index} is for {read[index].Symbol}");
                }

                foreach(PropertyInfo field in schema.Fields)
                {
                    object readValue = field.GetValue(read[index]);
                    object expectedValue = field.GetValue(expected[index]);
                    if(!Equals(readValue, expectedValue))
                    {
                        return Invariant($"{label}: record {index} {field.Name} read {readValue ?? "null"}, expected {expectedValue ?? "null"}");
                    }
                }
            }

            return null;
        }
    }
}
