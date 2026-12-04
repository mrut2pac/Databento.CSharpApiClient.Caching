using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.Benchmarks.UnitTests
{
    [TestClass]
    public sealed class ReadCheckTests
    {
        private static readonly DateTime Day = new(2026, 10, 16, 0, 0, 0, DateTimeKind.Utc);

        [TestMethod]
        [DataRow(null)]
        [DataRow(ArchiveFormat.Parquet)]
        [DataRow(ArchiveFormat.DbnPack)]
        public async Task Compare_CacheReadsOfAnImportedCache_MatchTheReference(ArchiveFormat? format)
        {
            using TestCache source = new();
            source.WriteCbbo("SPXW  261016C06600000", Day);
            source.WriteCbbo("SPXW  261016P06600000", Day, records: 7);
            source.WriteBbo("MESZ6", Day);
            string reference = Path.Combine(source.Folder, "reference");
            string cache = Path.Combine(source.Folder, "cache");
            await ImportStep.ImportAsync(source.Root, reference, cache, 2, null, null, CancellationToken.None);
            if(format.HasValue)
            {
                await new DatabentoArchiveCompactor(new ArchiveCompactorOptions { CacheRoot = cache, ArchiveFormat = format }).CompactAsync(CancellationToken.None);
            }

            RealCache listed = RealCache.List(reference);
            using CachedDatabentoClient client = new(new CachedDatabentoClientOptions { CacheRoot = cache, Role = CacheRole.Offline });
            int compared = 0;
            foreach(SchemaGroup group in listed.Groups)
            {
                foreach(SymbolDay symbolDay in group.SymbolDays)
                {
                    RecordSchema schema = RecordSchema.Get(symbolDay.Schema);
                    IRecord[] read = await schema.ReadCachedAsync(client, symbolDay, CancellationToken.None);
                    IRecord[] expected = await listed.ReadExpectedAsync(symbolDay, CancellationToken.None);

                    Assert.IsNull(ReadCheck.Compare(read, expected, schema, symbolDay));
                    Assert.IsTrue(read.Length > 0);
                    ++compared;
                }
            }

            Assert.AreEqual(3, compared);
        }

        [TestMethod]
        public async Task Compare_OneFieldChangedInTheReference_IsAMismatchThatNamesIt()
        {
            using TestCache source = new();
            const string Symbol = "SPXW  261016C06600000";
            source.WriteCbbo(Symbol, Day);
            string reference = Path.Combine(source.Folder, "reference");
            string cache = Path.Combine(source.Folder, "cache");
            await ImportStep.ImportAsync(source.Root, reference, cache, 2, null, null, CancellationToken.None);
            RealCache listed = RealCache.List(reference);
            SymbolDay symbolDay = listed.Groups[0].SymbolDays[0];
            await TestCache.ChangeFirstBidSizeAsync(listed.PathOf(symbolDay), Symbol, Day);
            using CachedDatabentoClient client = new(new CachedDatabentoClientOptions { CacheRoot = cache, Role = CacheRole.Offline });
            RecordSchema schema = RecordSchema.Get(symbolDay.Schema);

            string mismatch = ReadCheck.Compare(
                await schema.ReadCachedAsync(client, symbolDay, CancellationToken.None),
                await listed.ReadExpectedAsync(symbolDay, CancellationToken.None),
                schema,
                symbolDay);

            Assert.IsNotNull(mismatch);
            StringAssert.Contains(mismatch, Symbol);
            StringAssert.Contains(mismatch, "record 0 BidSize");
        }

        [TestMethod]
        public void Compare_DifferentCounts_IsAMismatch()
        {
            SymbolDay symbolDay = new(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, "SPY", Day);

            string mismatch = ReadCheck.Compare(Array.Empty<IRecord>(), new IRecord[] { new CbboRecordDbn() }, RecordSchema.Get(symbolDay.Schema), symbolDay);

            StringAssert.Contains(mismatch, "0 records read, 1 expected");
        }

        [TestMethod]
        public void Compare_ReadOfAnotherSymbol_IsAMismatch()
        {
            SymbolDay symbolDay = new(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, "SPY", Day);

            string mismatch = ReadCheck.Compare(new IRecord[] { new CbboRecordDbn { Symbol = "QQQ" } }, new IRecord[] { new CbboRecordDbn() }, RecordSchema.Get(symbolDay.Schema), symbolDay);

            StringAssert.Contains(mismatch, "record 0 is for QQQ");
        }

        [TestMethod]
        public void Compare_ReadWithoutASymbol_MatchesAsADayFileOfNoSymbolsDoes()
        {
            SymbolDay symbolDay = new(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, "SPY", Day);

            Assert.IsNull(ReadCheck.Compare(new IRecord[] { new CbboRecordDbn() }, new IRecord[] { new CbboRecordDbn() }, RecordSchema.Get(symbolDay.Schema), symbolDay));
        }

        [TestMethod]
        public void Get_EverySchemaTheCacheServes_IsKnown()
        {
            foreach(string name in new[] { "cbbo-1s", "cbbo-1m", "bbo-1s", "bbo-1m", "tcbbo", "trades", "ohlcv-1s", "ohlcv-1m", "ohlcv-1h", "ohlcv-1d", "statistics" })
            {
                Assert.AreEqual(name, RecordSchema.Get(name).Name);
            }

            Assert.IsFalse(RecordSchema.TryGet("definition", out _));
        }
    }
}
