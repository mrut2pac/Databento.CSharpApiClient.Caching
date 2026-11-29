using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive.Columns;
using Databento.CSharpApiClient.Caching.Archive.Schemas;
using Databento.CSharpApiClient.DataModel;

using Parquet;

namespace Databento.CSharpApiClient.Caching.UnitTests.Export
{
    /// <summary>
    /// Reads an exported Parquet file back into records, through the archive's own columns
    /// </summary>
    internal static class ExportedFiles
    {
        /// <summary>
        /// Reads every row of a plain Parquet file of the schema's columns
        /// </summary>
        /// <returns>Each row's raw symbol, day and record, in file order</returns>
        public static async Task<List<(string Symbol, DateOnly Date, TRecord Record)>> ReadAsync<TSource, TRecord>(string path, ArchiveRecordSchema<TSource, TRecord> schema)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            List<(string, DateOnly, TRecord)> rows = new();
            await using FileStream stream = File.OpenRead(path);
            await using ParquetReader reader = await ParquetReader.CreateAsync(stream, new ParquetOptions { UseDateOnlyTypeForDates = true });
            for(int group = 0; group < reader.RowGroupCount; ++group)
            {
                using ParquetRowGroupReader rowGroup = reader.OpenRowGroupReader(group);
                int count = (int)rowGroup.RowCount;
                string[] symbols = new string[count];
                await rowGroup.ReadAsync(schema.RawSymbolField, symbols);
                DateOnly[] dates = new DateOnly[count];
                await rowGroup.ReadAsync<DateOnly>(schema.DateField, dates);
                TRecord[] records = new TRecord[count];
                for(int i = 0; i < count; ++i)
                {
                    records[i] = schema.CreateRecord(symbols[i]);
                }

                foreach(ArchiveColumn<TSource, TRecord> column in schema.Columns)
                {
                    object values = await column.ReadValuesAsync(rowGroup);
                    column.Fill(values, 0, records, 0, count);
                    column.ReturnValues(values);
                }

                for(int i = 0; i < count; ++i)
                {
                    rows.Add((symbols[i], dates[i], records[i]));
                }
            }

            return rows;
        }
    }
}
