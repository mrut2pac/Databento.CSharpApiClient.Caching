// Ignore Spelling: Cbbo

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Archive.Schemas;
using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Parquet;
using Parquet.Meta;

namespace Databento.CSharpApiClient.Caching.UnitTests.Archive
{
    /// <summary>
    /// The plain Parquet an export writes: the archive's columns, the caller's row groups and compression, and no archive index
    /// </summary>
    [TestClass]
    public class ArchiveFilePlainTests
    {
        private const string Call = "SPXW  261016C06600000";

        private const string Put = "SPXW  261016P06600000";

        private static readonly DateTime October15 = new(2026, 10, 15);

        private static readonly DateTime October16 = new(2026, 10, 16);

        [TestMethod]
        public async Task WritePlainAsync_WritesTheArchiveColumnsAndNoIndex()
        {
            CbboRecordDbn[] callRecords = CreateRecords(2, 10);
            CbboRecordDbn[] putRecords = CreateRecords(1, 20);
            ArchiveSymbolDay<ICbboRecord>[] symbolDays =
            {
                new(Call, October16, callRecords),
                new(Put, October16, putRecords),
            };

            using MemoryStream stream = new();
            long rows = await ArchiveFile.WritePlainAsync(stream, Schema(), ToAsync(symbolDays), Settings(ArchiveFile.DefaultRowGroupSize));

            Assert.AreEqual(3L, rows);
            stream.Position = 0;
            await using ParquetReader reader = await ParquetReader.CreateAsync(stream, new ParquetOptions { UseDateOnlyTypeForDates = true });
            CollectionAssert.AreEqual(Schema().ParquetSchema.GetDataFields().Select(field => field.Name).ToArray(), reader.Schema.GetDataFields().Select(field => field.Name).ToArray());
            Assert.IsFalse(reader.CustomMetadata.ContainsKey(ArchiveIndex.MetadataKey), "an export carries no archive index");

            ParquetRowGroupReader rowGroup = reader.OpenRowGroupReader(0);
            string[] symbols = new string[rowGroup.RowCount];
            await rowGroup.ReadAsync(Schema().RawSymbolField, symbols);
            DateOnly[] dates = new DateOnly[rowGroup.RowCount];
            await rowGroup.ReadAsync<DateOnly>(Schema().DateField, dates);
            double?[] prices = new double?[rowGroup.RowCount];
            await rowGroup.ReadAsync<double>(Schema().ParquetSchema.GetDataFields().Single(field => field.Name == "price"), prices);

            CollectionAssert.AreEqual(new[] { Call, Call, Put }, symbols);
            CollectionAssert.AreEqual(Enumerable.Repeat(DateOnly.FromDateTime(October16), 3).ToArray(), dates);
            CollectionAssert.AreEqual(callRecords.Concat(putRecords).Select(record => (double?)record.Price).ToArray(), prices);
        }

        [TestMethod]
        public async Task WritePlainAsync_CutsRowGroupsAtTheGivenSize()
        {
            ArchiveSymbolDay<ICbboRecord>[] symbolDays =
            {
                new(Call, October15, CreateRecords(12, 10)),
                new(Call, October16, CreateRecords(13, 30)),
            };

            using MemoryStream stream = new();
            await ArchiveFile.WritePlainAsync(stream, Schema(), ToAsync(symbolDays), Settings(10));

            stream.Position = 0;
            await using ParquetReader reader = await ParquetReader.CreateAsync(stream);
            CollectionAssert.AreEqual(new long[] { 10, 10, 5 }, Enumerable.Range(0, reader.RowGroupCount).Select(i => reader.OpenRowGroupReader(i).RowCount).ToArray());
        }

        [TestMethod]
        [DataRow(ExportCompression.Zstd, CompressionCodec.ZSTD)]
        [DataRow(ExportCompression.Snappy, CompressionCodec.SNAPPY)]
        [DataRow(ExportCompression.Gzip, CompressionCodec.GZIP)]
        [DataRow(ExportCompression.None, CompressionCodec.UNCOMPRESSED)]
        public async Task WritePlainAsync_UsesTheGivenCompression(ExportCompression compression, CompressionCodec codec)
        {
            ArchiveSymbolDay<ICbboRecord>[] symbolDays = { new(Call, October16, CreateRecords(3, 10)) };

            using MemoryStream stream = new();
            await ArchiveFile.WritePlainAsync(stream, Schema(), ToAsync(symbolDays), new ExportParquetSettings(ArchiveFile.DefaultRowGroupSize, compression, CompressionLevel.Optimal));

            stream.Position = 0;
            await using ParquetReader reader = await ParquetReader.CreateAsync(stream);
            Assert.IsTrue(reader.Metadata.RowGroups.SelectMany(rowGroup => rowGroup.Columns).All(column => column.MetaData.Codec == codec), compression.ToString());
        }

        [TestMethod]
        public async Task WritePlainAsync_SymbolDaysOutOfOrder_Throws()
        {
            ArchiveSymbolDay<ICbboRecord>[] symbolDays =
            {
                new(Put, October16, CreateRecords(1, 10)),
                new(Call, October16, CreateRecords(1, 20)),
            };

            using MemoryStream stream = new();
            await Assert.ThrowsExceptionAsync<ArgumentException>(() => ArchiveFile.WritePlainAsync(stream, Schema(), ToAsync(symbolDays), Settings(ArchiveFile.DefaultRowGroupSize)));
        }

        [TestMethod]
        public async Task WritePlainAsync_ASymbolDayInConsecutiveParts_WritesThemInOrderAsOneDay()
        {
            CbboRecordDbn[] first = CreateRecords(2, 10);
            CbboRecordDbn[] second = CreateRecords(3, 20);
            ArchiveSymbolDay<ICbboRecord>[] symbolDays =
            {
                new(Call, October16, first),
                new(Call, October16, second),
                new(Put, October16, CreateRecords(1, 30)),
            };

            using MemoryStream stream = new();
            long rows = await ArchiveFile.WritePlainAsync(stream, Schema(), ToAsync(symbolDays), Settings(2));

            Assert.AreEqual(6L, rows);
            stream.Position = 0;
            await using ParquetReader reader = await ParquetReader.CreateAsync(stream, new ParquetOptions { UseDateOnlyTypeForDates = true });
            List<double?> prices = new();
            for(int group = 0; group < reader.RowGroupCount; ++group)
            {
                ParquetRowGroupReader rowGroup = reader.OpenRowGroupReader(group);
                double?[] groupPrices = new double?[rowGroup.RowCount];
                await rowGroup.ReadAsync<double>(Schema().ParquetSchema.GetDataFields().Single(field => field.Name == "price"), groupPrices);
                prices.AddRange(groupPrices);
            }

            CollectionAssert.AreEqual(first.Concat(second).Select(record => (double?)record.Price).ToArray(), prices.Take(5).ToArray());
        }

        [TestMethod]
        public async Task WritePlainAsync_APartAfterAnotherSymbolDay_Throws()
        {
            ArchiveSymbolDay<ICbboRecord>[] symbolDays =
            {
                new(Call, October16, CreateRecords(1, 10)),
                new(Put, October16, CreateRecords(1, 20)),
                new(Call, October16, CreateRecords(1, 30)),
            };

            using MemoryStream stream = new();
            await Assert.ThrowsExceptionAsync<ArgumentException>(() => ArchiveFile.WritePlainAsync(stream, Schema(), ToAsync(symbolDays), Settings(ArchiveFile.DefaultRowGroupSize)));
        }

        private static CbboArchiveSchema Schema()
        {
            return new CbboArchiveSchema(RType.Cbbo1M);
        }

        private static ExportParquetSettings Settings(int rowGroupSize)
        {
            return new ExportParquetSettings(rowGroupSize, ExportCompression.Zstd, CompressionLevel.Optimal);
        }

        private static CbboRecordDbn[] CreateRecords(int count, int seed)
        {
            return Enumerable.Range(seed, count).Select(ArchiveTestRecords.CreateFullyPopulated<CbboRecordDbn>).ToArray();
        }

        private static async IAsyncEnumerable<ArchiveSymbolDay<ICbboRecord>> ToAsync(IEnumerable<ArchiveSymbolDay<ICbboRecord>> symbolDays)
        {
            foreach(ArchiveSymbolDay<ICbboRecord> symbolDay in symbolDays)
            {
                yield return symbolDay;
            }

            await Task.CompletedTask;
        }
    }
}
