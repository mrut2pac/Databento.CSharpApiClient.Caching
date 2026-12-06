// Ignore Spelling: Cbbo Tcbbo Ohlcv Bbo

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Archive.DbnPack;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.Caching.UnitTests.Client;
using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;
using Databento.CSharpApiClient.DataModel.Json;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests
{
    /// <summary>
    /// A cache set to <see cref="ArchiveFormat.DbnPack"/> compacts its day files into DbnPack files, rebuilt whole by each run that adds days, read by the client and unpacked like Parquet files;
    /// a cache converts between the formats group by group, keeping every day.
    /// </summary>
    [TestClass]
    public class DbnPackCompactionTests
    {
        private const string Call = "SPXW  261016C06600000";

        private const string Put = "SPXW  261016P06600000";

        private const string SpyCall = "SPY   261016C00600000";

        private const string SpyPut = "SPY   261016P00600000";

        private const string FirstFile = "OPRA.PILLAR_cbbo-1m_SPXW.OPT_2026-10.UTC_20261119T021530.full.dbnpack";

        private const string LaterFile = "OPRA.PILLAR_cbbo-1m_SPXW.OPT_2026-10.UTC_20261119T031530.full.dbnpack";

        private static readonly DateTime October15 = new(2026, 10, 15);

        private static readonly DateTime October16 = new(2026, 10, 16);

        private static readonly DateTime NowUtc = new(2026, 11, 19, 2, 15, 30, DateTimeKind.Utc);

        private CacheFixture cache;

        private FakeTimeProvider clock;

        [TestInitialize]
        public void TestInitialize()
        {
            this.cache = new CacheFixture();
            this.clock = new FakeTimeProvider(NowUtc);
        }

        [TestCleanup]
        public void TestCleanup()
        {
            this.cache.Dispose();
        }

        [TestMethod]
        public async Task Compact_DbnPack_PublishesADbnPackFileTheArchiveServesAndRecordsTheFormat()
        {
            string[] dayFiles =
            {
                this.cache.SaveCbbo(Call, October16, 6600.25, 6600.5, 6600.75),
                this.cache.SaveCbbo(Put, October16, 12.5),
                this.cache.SaveCbbo(Call, October15),
            };

            ArchiveCompactionReport report = await this.CompactAsync(ArchiveFormat.DbnPack);

            Assert.AreEqual(0, report.FailedGroups.Count, string.Join(Environment.NewLine, report.FailedGroups.Select(failure => failure.Exception.ToString())));
            Assert.AreEqual(1, report.FullFilesWritten);
            Assert.AreEqual(0, report.DeltasWritten);
            Assert.AreEqual(3L, report.DayFilesAbsorbed);
            Assert.AreEqual(3L, report.SymbolDaysWritten);
            Assert.AreEqual(4L, report.RowsWritten);
            Assert.AreEqual(new FileInfo(Path.Combine(this.cache.CbboDirectory, FirstFile)).Length, report.BytesAfter);
            Assert.IsTrue(dayFiles.All(path => !File.Exists(path)));
            CollectionAssert.AreEqual(new[] { FirstFile }, this.cache.CbboArchiveFileNames());
            CollectionAssert.AreEqual(new[] { 6600.25, 6600.5, 6600.75 }, (await this.cache.ReadServedCbboAsync(Call, October16)).Select(record => record.Price).ToArray());
            Assert.AreEqual(12.5, (await this.cache.ReadServedCbboAsync(Put, October16)).Single().Price);
            Assert.AreEqual(0, (await this.cache.ReadServedCbboAsync(Call, October15)).Length, "an empty day stays an empty, final day");

            CacheMetadata metadata = CacheMetadata.Read(this.cache.Root);
            Assert.AreEqual(ArchiveFormat.DbnPack, metadata.ArchiveFormat);
            Assert.AreEqual(CacheMetadata.DbnPack02FormatVersion, metadata.FormatVersion, "so 1.9, which cannot read DBNPK02 files, refuses the cache");
        }

        [TestMethod]
        public async Task Compact_DbnPackAgainWithFormatUnset_RebuildsTheFileWithTheNewDays()
        {
            this.cache.SaveCbbo(Call, October16, 6600.25);
            this.cache.SaveCbbo(Put, October16, 12.5);
            await this.CompactAsync(ArchiveFormat.DbnPack);
            this.clock.Advance(TimeSpan.FromHours(1));
            this.cache.SaveCbbo(Call, October15, 6601.5);
            this.cache.SaveCbbo(Put, October16, 13.5);

            ArchiveCompactionReport report = await this.CompactAsync(null, CompactionMode.Delta);

            Assert.AreEqual(1, report.FullFilesWritten, "a DbnPack file has no delta, whatever the mode");
            Assert.AreEqual(0, report.DeltasWritten);
            Assert.AreEqual(3L, report.SymbolDaysWritten);
            CollectionAssert.AreEqual(new[] { LaterFile }, this.cache.CbboArchiveFileNames(), "the format the cache records is kept, and the file it replaces retired");
            Assert.AreEqual(6600.25, (await this.cache.ReadServedCbboAsync(Call, October16)).Single().Price);
            Assert.AreEqual(6601.5, (await this.cache.ReadServedCbboAsync(Call, October15)).Single().Price);
            Assert.AreEqual(13.5, (await this.cache.ReadServedCbboAsync(Put, October16)).Single().Price, "a day file replaces the day it had");
            Assert.AreEqual(0, this.cache.DayFiles(this.cache.CbboDirectory).Length);
        }

        [TestMethod]
        public async Task Compact_NoNewDayFiles_LeavesTheDbnPackFile()
        {
            this.cache.SaveCbbo(Call, October16, 6600.25);
            await this.CompactAsync(ArchiveFormat.DbnPack);
            this.clock.Advance(TimeSpan.FromHours(1));

            ArchiveCompactionReport report = await this.CompactAsync(ArchiveFormat.DbnPack, CompactionMode.Full);

            Assert.AreEqual(0, report.GroupsCompacted);
            CollectionAssert.AreEqual(new[] { FirstFile }, this.cache.CbboArchiveFileNames());
        }

        [TestMethod]
        public async Task Compact_RebuildModeDbnPackVersionAlone_IsRewrittenAsDbnPack()
        {
            this.cache.SaveCbbo(Call, October16, 6600.25, 6600.5);
            await this.CompactAsync(ArchiveFormat.DbnPack);
            CollectionAssert.AreEqual(new[] { FirstFile }, this.cache.CbboArchiveFileNames());
            this.clock.Advance(TimeSpan.FromHours(1));

            ArchiveCompactionReport report = await this.CompactAsync(null, CompactionMode.Rebuild);

            Assert.AreEqual(1, report.GroupsCompacted);
            Assert.AreEqual(0L, report.DayFilesAbsorbed);
            CollectionAssert.AreEqual(new[] { LaterFile }, this.cache.CbboArchiveFileNames(), "the format recorded is kept");
            CollectionAssert.AreEqual(new[] { 6600.25, 6600.5 }, (await this.cache.ReadServedCbboAsync(Call, October16)).Select(record => record.Price).ToArray());
        }

        [TestMethod]
        public async Task Compact_MonthOfADbnPack01File_RewritesItAsDbnPack02WithEveryDay()
        {
            this.cache.SaveCbbo(Call, October16, 6600.25, 6600.5);
            await this.CompactAsync(ArchiveFormat.DbnPack);
            string firstPath = Path.Combine(this.cache.CbboDirectory, FirstFile);
            await RewriteAsDbnPack01Async(firstPath);
            Assert.AreEqual(1, await GetFormatVersionAsync(firstPath));
            CollectionAssert.AreEqual(new[] { 6600.25, 6600.5 }, (await this.cache.ReadServedCbboAsync(Call, October16)).Select(record => record.Price).ToArray(), "a DBNPK01 file is still read");
            this.clock.Advance(TimeSpan.FromHours(1));
            this.cache.SaveCbbo(Put, October16, 12.5);
            File.WriteAllText(Path.Combine(this.cache.Root, CacheMetadata.FileName), "{\"format_version\":3,\"day_cutoff\":\"UTC\",\"archive_format\":\"dbnpack\"}");

            ArchiveCompactionReport report = await this.CompactAsync(null);

            Assert.AreEqual(0, report.FailedGroups.Count, string.Join(Environment.NewLine, report.FailedGroups.Select(failure => failure.Exception.ToString())));
            CollectionAssert.AreEqual(new[] { LaterFile }, this.cache.CbboArchiveFileNames());
            Assert.AreEqual(2, await GetFormatVersionAsync(Path.Combine(this.cache.CbboDirectory, LaterFile)));
            CollectionAssert.AreEqual(new[] { 6600.25, 6600.5 }, (await this.cache.ReadServedCbboAsync(Call, October16)).Select(record => record.Price).ToArray());
            Assert.AreEqual(12.5, (await this.cache.ReadServedCbboAsync(Put, October16)).Single().Price);
            Assert.AreEqual(CacheMetadata.DbnPack02FormatVersion, CacheMetadata.Read(this.cache.Root).FormatVersion, "a 1.9 cache of DBNPK01 files, marked version 4 before its first DBNPK02 file");
        }

        [TestMethod]
        [DataRow(CompactionMode.Auto)]
        [DataRow(CompactionMode.Full)]
        [DataRow(CompactionMode.Delta)]
        public async Task Compact_MonthGainsADay_CopiesTheBlocksOfTheDaysItHad(CompactionMode mode)
        {
            this.cache.SaveCbbo(Call, October16, 6600.25, 6600.5);
            this.cache.SaveCbbo(Call, October15);
            await this.CompactAsync(ArchiveFormat.DbnPack);
            string firstPath = Path.Combine(this.cache.CbboDirectory, FirstFile);
            await RewriteDaysAsync(firstPath, WithUntransformedSlices);
            string[] callBefore = await BlocksOfAsync(firstPath, Call, 16);
            this.clock.Advance(TimeSpan.FromHours(1));
            this.cache.SaveCbbo(Put, October16, 12.5);

            ArchiveCompactionReport report = await this.CompactAsync(null, mode);

            Assert.AreEqual(0, report.FailedGroups.Count, string.Join(Environment.NewLine, report.FailedGroups.Select(failure => failure.Exception.ToString())));
            CollectionAssert.AreEqual(new[] { LaterFile }, this.cache.CbboArchiveFileNames());
            string laterPath = Path.Combine(this.cache.CbboDirectory, LaterFile);
            CollectionAssert.AreEqual(callBefore, await BlocksOfAsync(laterPath, Call, 16), "copied as they were, not encoded by the table again");
            CollectionAssert.AreEqual(new[] { 6600.25, 6600.5 }, (await this.cache.ReadServedCbboAsync(Call, October16)).Select(record => record.Price).ToArray());
            Assert.AreEqual(0, (await this.cache.ReadServedCbboAsync(Call, October15)).Length, "an empty day is copied as its header block alone");
            Assert.AreEqual(12.5, (await this.cache.ReadServedCbboAsync(Put, October16)).Single().Price);
            Assert.AreEqual(3L, report.SymbolDaysWritten);
            Assert.AreEqual(3L, report.RowsWritten);
        }

        [TestMethod]
        public async Task Compact_RebuildAtAnotherLevel_EncodesEveryDayAtItAndReadsItBackExactly()
        {
            double[] prices = VaryingPrices();
            this.cache.SaveCbbo(Call, October16, prices);
            await this.CompactAsync(ArchiveFormat.DbnPack);
            string[] atDefaultLevel = await BlocksOfAsync(Path.Combine(this.cache.CbboDirectory, FirstFile), Call, 16);
            this.clock.Advance(TimeSpan.FromHours(1));

            ArchiveCompactionReport report = await this.CompactAsync(null, CompactionMode.Rebuild, options => options.DbnBlockCompressionLevel = 19);

            Assert.AreEqual(0, report.FailedGroups.Count, string.Join(Environment.NewLine, report.FailedGroups.Select(failure => failure.Exception.ToString())));
            CollectionAssert.AreEqual(new[] { LaterFile }, this.cache.CbboArchiveFileNames());
            string[] atLevel19 = await BlocksOfAsync(Path.Combine(this.cache.CbboDirectory, LaterFile), Call, 16);
            CollectionAssert.AreNotEqual(atDefaultLevel, atLevel19, "a rebuild encodes the day again, at the level the options name");
            CollectionAssert.AreEqual(prices, (await this.cache.ReadServedCbboAsync(Call, October16)).Select(record => record.Price).ToArray());
        }

        [TestMethod]
        [DataRow(DbnBlockEncodingChoice.Smallest, "02", DisplayName = "Smallest: encoding 2, the smaller for a day of minutes")]
        [DataRow(DbnBlockEncodingChoice.ZstdOnly, "00")]
        [DataRow(DbnBlockEncodingChoice.WordTransformShuffleZstd, "02")]
        public async Task Compact_RebuildWithAnEncodingChoice_WritesTheDayInItAndReadsItBackExactly(DbnBlockEncodingChoice choice, string expectedEncoding)
        {
            double[] prices = VaryingPrices();
            this.cache.SaveCbbo(Call, October16, prices);
            await this.CompactAsync(ArchiveFormat.DbnPack);
            this.clock.Advance(TimeSpan.FromHours(1));

            ArchiveCompactionReport report = await this.CompactAsync(null, CompactionMode.Rebuild, options => options.DbnBlockEncoding = choice);

            Assert.AreEqual(0, report.FailedGroups.Count, string.Join(Environment.NewLine, report.FailedGroups.Select(failure => failure.Exception.ToString())));
            string[] blocks = await BlocksOfAsync(Path.Combine(this.cache.CbboDirectory, LaterFile), Call, 16);
            Assert.AreEqual(2, blocks.Length, "the header and the day's one slice");
            Assert.AreEqual(expectedEncoding, blocks[1][..2], "the slice block's first byte names its encoding");
            CollectionAssert.AreEqual(prices, (await this.cache.ReadServedCbboAsync(Call, October16)).Select(record => record.Price).ToArray());
        }

        [TestMethod]
        public async Task Compact_RebuildByDefault_WritesEncoding2WhereSmallestKeepsPlainZstd()
        {
            this.cache.SaveCbbo(Call, October16, 12.5);
            await this.CompactAsync(ArchiveFormat.DbnPack, CompactionMode.Auto, options => options.DbnBlockEncoding = DbnBlockEncodingChoice.Smallest);
            Assert.AreEqual("00", (await BlocksOfAsync(Path.Combine(this.cache.CbboDirectory, FirstFile), Call, 16))[1][..2], "Smallest keeps one record in plain zstd");
            this.clock.Advance(TimeSpan.FromHours(1));

            ArchiveCompactionReport report = await this.CompactAsync(null, CompactionMode.Rebuild);

            Assert.AreEqual(0, report.FailedGroups.Count, string.Join(Environment.NewLine, report.FailedGroups.Select(failure => failure.Exception.ToString())));
            Assert.AreEqual("02", (await BlocksOfAsync(Path.Combine(this.cache.CbboDirectory, LaterFile), Call, 16))[1][..2]);
            Assert.AreEqual(12.5, (await this.cache.ReadServedCbboAsync(Call, October16)).Single().Price);
        }

        [TestMethod]
        public async Task Compact_ByDefault_WritesStatisticsInPlainZstd_AndAnOverrideOfTheSchemaWins()
        {
            DateTime received = new(2026, 10, 16, 13, 30, 0, DateTimeKind.Utc);
            StatisticsRecordJson[] records = Enumerable.Range(0, 400)
                .Select(index => new StatisticsRecordJson { Header = Header(RType.Statistics), Price = double.NaN, Quantity = 321 + index, TsReceivedUtc = received.AddSeconds(index) })
                .ToArray();
            this.cache.SaveDayFile(CacheFixture.Opra, Schema.Statistics, Call, October16, records);
            this.cache.SaveCbbo(Call, October16, VaryingPrices());
            await this.CompactAsync(ArchiveFormat.DbnPack);
            Assert.AreEqual("00", (await this.StatisticsBlocksAsync())[1][..2], "statistics are written in plain zstd, however many records a day holds");
            Assert.AreEqual("02", (await BlocksOfAsync(Path.Combine(this.cache.CbboDirectory, FirstFile), Call, 16))[1][..2], "the other schemas in encoding 2");
            this.clock.Advance(TimeSpan.FromHours(1));

            ArchiveCompactionReport report = await this.CompactAsync(
                null,
                CompactionMode.Rebuild,
                options =>
                {
                    options.DbnBlockEncoding = DbnBlockEncodingChoice.ZstdOnly;
                    options.DbnBlockEncodingBySchema = new Dictionary<string, DbnBlockEncodingChoice> { [Schema.Statistics] = DbnBlockEncodingChoice.WordTransformShuffleZstd };
                });

            Assert.AreEqual(0, report.FailedGroups.Count, string.Join(Environment.NewLine, report.FailedGroups.Select(failure => failure.Exception.ToString())));
            Assert.AreEqual("02", (await this.StatisticsBlocksAsync())[1][..2], "the schema's own choice wins over the one for all");
            Assert.AreEqual("00", (await BlocksOfAsync(Path.Combine(this.cache.CbboDirectory, LaterFile), Call, 16))[1][..2], "the one for all takes the other schemas");
            CollectionAssert.AreEqual(
                records.Select(record => record.Quantity).ToArray(),
                (await this.cache.ReadServedAsync(DayFileFormats.Statistics, CacheFixture.Opra, Call, October16)).Select(record => record.Quantity).ToArray());
        }

        [TestMethod]
        public async Task Compact_EncodingChoicesChangedAfterConstruction_DoNotReachTheRun()
        {
            this.cache.SaveCbbo(Call, October16, VaryingPrices());
            Dictionary<string, DbnBlockEncodingChoice> bySchema = new() { [Schema.ConsolidatedBBO1Min] = DbnBlockEncodingChoice.ZstdOnly };
            ArchiveCompactorOptions options = this.cache.CreateOptions(this.clock);
            options.ArchiveFormat = ArchiveFormat.DbnPack;
            options.DbnBlockEncodingBySchema = bySchema;
            DatabentoArchiveCompactor compactor = new(options);

            bySchema[Schema.ConsolidatedBBO1Min] = DbnBlockEncodingChoice.WordTransformShuffleZstd;
            options.DbnBlockEncodingBySchema = new Dictionary<string, DbnBlockEncodingChoice>();
            options.DbnBlockEncoding = DbnBlockEncodingChoice.WordTransformShuffleZstd;
            ArchiveCompactionReport report = await compactor.CompactAsync();

            Assert.AreEqual(0, report.FailedGroups.Count, string.Join(Environment.NewLine, report.FailedGroups.Select(failure => failure.Exception.ToString())));
            Assert.AreEqual("00", (await BlocksOfAsync(Path.Combine(this.cache.CbboDirectory, FirstFile), Call, 16))[1][..2], "the choice it was created with");
        }

        [TestMethod]
        public async Task Compact_MonthGainsADayUnderAnotherEncodingChoice_KeepsTheBlocksOfTheDaysItHad()
        {
            double[] prices = VaryingPrices();
            this.cache.SaveCbbo(Call, October16, prices);
            await this.CompactAsync(ArchiveFormat.DbnPack);
            string[] callBefore = await BlocksOfAsync(Path.Combine(this.cache.CbboDirectory, FirstFile), Call, 16);
            Assert.AreEqual("02", callBefore[1][..2]);
            this.clock.Advance(TimeSpan.FromHours(1));
            this.cache.SaveCbbo(Put, October16, VaryingPrices());

            ArchiveCompactionReport report = await this.CompactAsync(null, CompactionMode.Auto, options => options.DbnBlockEncoding = DbnBlockEncodingChoice.ZstdOnly);

            Assert.AreEqual(0, report.FailedGroups.Count, string.Join(Environment.NewLine, report.FailedGroups.Select(failure => failure.Exception.ToString())));
            string laterPath = Path.Combine(this.cache.CbboDirectory, LaterFile);
            CollectionAssert.AreEqual(callBefore, await BlocksOfAsync(laterPath, Call, 16), "a kept day is copied as its blocks, in the encoding it was written in");
            Assert.AreEqual("00", (await BlocksOfAsync(laterPath, Put, 16))[1][..2], "a new day is encoded under the choice set");
            CollectionAssert.AreEqual(prices, (await this.cache.ReadServedCbboAsync(Put, October16)).Select(record => record.Price).ToArray());
        }

        [TestMethod]
        public async Task Compact_MonthGainsADayAtAnotherLevel_KeepsTheBlocksOfTheDaysItHad()
        {
            double[] prices = VaryingPrices();
            this.cache.SaveCbbo(Call, October16, prices);
            await this.CompactAsync(ArchiveFormat.DbnPack);
            string[] callBefore = await BlocksOfAsync(Path.Combine(this.cache.CbboDirectory, FirstFile), Call, 16);
            this.clock.Advance(TimeSpan.FromHours(1));
            this.cache.SaveCbbo(Put, October16, 12.5);

            ArchiveCompactionReport report = await this.CompactAsync(null, CompactionMode.Auto, options => options.DbnBlockCompressionLevel = 19);

            Assert.AreEqual(0, report.FailedGroups.Count, string.Join(Environment.NewLine, report.FailedGroups.Select(failure => failure.Exception.ToString())));
            string laterPath = Path.Combine(this.cache.CbboDirectory, LaterFile);
            CollectionAssert.AreEqual(callBefore, await BlocksOfAsync(laterPath, Call, 16), "a kept day is copied as its blocks, at the level it was written at");
            CollectionAssert.AreEqual(prices, (await this.cache.ReadServedCbboAsync(Call, October16)).Select(record => record.Price).ToArray());
            Assert.AreEqual(12.5, (await this.cache.ReadServedCbboAsync(Put, October16)).Single().Price);
        }

        [TestMethod]
        public async Task Compact_Cbbo1SecMonthGainsADay_CopiesEverySliceAndARangeStillFindsTheRecordKeptBehind()
        {
            DateTime day = DateTime.SpecifyKind(October16, DateTimeKind.Utc);
            int[] seconds = { 5, 20 * 60, (13 * 3600) + (30 * 60), (13 * 3600) + (29 * 60), (24 * 3600) - 1 };
            this.cache.SaveDayFile(CacheFixture.Opra, Schema.ConsolidatedBBO1Sec, Call, October16, seconds.Select(second => Cbbo1SecAt(Call, day.AddSeconds(second))).ToArray());
            await this.CompactAsync(ArchiveFormat.DbnPack);
            string firstPath = this.Cbbo1SecArchiveFiles().Single();
            await RewriteDaysAsync(firstPath, WithUntransformedSlices);
            string[] callBefore = await BlocksOfAsync(firstPath, Call, 16);
            Assert.AreEqual(5, callBefore.Length, "the header and slices 0, 1, 54 and 95");
            this.clock.Advance(TimeSpan.FromHours(1));
            this.cache.SaveDayFile(CacheFixture.Opra, Schema.ConsolidatedBBO1Sec, Put, October16, Cbbo1SecAt(Put, day.AddHours(10)));

            ArchiveCompactionReport report = await this.CompactAsync(null);

            Assert.AreEqual(0, report.FailedGroups.Count, string.Join(Environment.NewLine, report.FailedGroups.Select(failure => failure.Exception.ToString())));
            string laterPath = this.Cbbo1SecArchiveFiles().Single();
            CollectionAssert.AreEqual(callBefore, await BlocksOfAsync(laterPath, Call, 16));
            await using(DbnPackArchiveReader<ICbboRecord, CbboRecordDbn> reader = await DbnPackArchiveReader<ICbboRecord, CbboRecordDbn>.OpenAsync(laterPath, DayFileFormats.Cbbo1Sec, 1))
            {
                CbboRecordDbn[] range = await reader.ReadSymbolDayAsync(Call, October16, new ArchiveTimeRange(day.AddHours(13), day.AddHours(13).AddMinutes(30)));
                CollectionAssert.Contains(range.Select(record => record.TsReceivedUtc).ToArray(), (DateTime?)day.AddSeconds((13 * 3600) + (29 * 60)), "the copy keeps the slice's flag");
            }
        }

        [TestMethod]
        public async Task Compact_ByDayThenSymbolMonthGainsADay_CopiesTheDaysItHadInThatOrder()
        {
            this.cache.SaveCbbo(Call, October16, 6600.25);
            this.cache.SaveCbbo(Put, October15, 12.5);
            await this.CompactAsync(ArchiveFormat.DbnPack, configure: options => options.DbnBlockOrder = DbnBlockOrder.ByDayThenSymbol);
            string firstPath = Path.Combine(this.cache.CbboDirectory, FirstFile);
            await RewriteDaysAsync(firstPath, WithUntransformedSlices);
            string[] callBefore = await BlocksOfAsync(firstPath, Call, 16);
            string[] putBefore = await BlocksOfAsync(firstPath, Put, 15);
            this.clock.Advance(TimeSpan.FromHours(1));
            this.cache.SaveCbbo(Call, October15, 6599.5);

            ArchiveCompactionReport report = await this.CompactAsync(null, configure: options => options.DbnBlockOrder = DbnBlockOrder.ByDayThenSymbol);

            Assert.AreEqual(0, report.FailedGroups.Count, string.Join(Environment.NewLine, report.FailedGroups.Select(failure => failure.Exception.ToString())));
            string laterPath = Path.Combine(this.cache.CbboDirectory, LaterFile);
            CollectionAssert.AreEqual(callBefore, await BlocksOfAsync(laterPath, Call, 16));
            CollectionAssert.AreEqual(putBefore, await BlocksOfAsync(laterPath, Put, 15));
            using(DbnPackReader reader = await DbnPackReader.OpenAsync(laterPath, CancellationToken.None))
            {
                CollectionAssert.AreEqual(new[] { (Call, 15), (Put, 15), (Call, 16) }, reader.Index.ListByOffset().Select(entry => (entry.Symbol, (int)entry.Entry.Day)).ToArray());
            }

            Assert.AreEqual(6599.5, (await this.cache.ReadServedCbboAsync(Call, October15)).Single().Price);
        }

        [TestMethod]
        public async Task Compact_EmptyDaysDroppedAndAnEmptyDayToCopy_LeavesItOut()
        {
            this.cache.SaveCbbo(Call, October16, 6600.25);
            this.cache.SaveCbbo(Call, October15);
            await this.CompactAsync(ArchiveFormat.DbnPack);
            this.clock.Advance(TimeSpan.FromHours(1));
            this.cache.SaveCbbo(Put, October16, 12.5);

            ArchiveCompactionReport report = await this.CompactAsync(null, configure: options => options.EmptyDayArchiving = EmptyDayArchiving.Drop);

            Assert.AreEqual(0, report.FailedGroups.Count, string.Join(Environment.NewLine, report.FailedGroups.Select(failure => failure.Exception.ToString())));
            Assert.AreEqual(2L, report.SymbolDaysWritten);
            using(DbnPackReader reader = await DbnPackReader.OpenAsync(Path.Combine(this.cache.CbboDirectory, LaterFile), CancellationToken.None))
            {
                CollectionAssert.AreEqual(new[] { (Call, 16), (Put, 16) }, reader.Index.ListByOffset().Select(entry => (entry.Symbol, (int)entry.Entry.Day)).ToArray());
            }
        }

        [TestMethod]
        public async Task Compact_DayFileReplacesADay_EncodesItAndCopiesTheOthers()
        {
            this.cache.SaveCbbo(Call, October16, 6600.25);
            this.cache.SaveCbbo(Put, October16, 12.5);
            await this.CompactAsync(ArchiveFormat.DbnPack);
            string firstPath = Path.Combine(this.cache.CbboDirectory, FirstFile);
            await RewriteDaysAsync(firstPath, WithUntransformedSlices);
            string[] callBefore = await BlocksOfAsync(firstPath, Call, 16);
            string[] putBefore = await BlocksOfAsync(firstPath, Put, 16);
            this.clock.Advance(TimeSpan.FromHours(1));
            this.cache.SaveCbbo(Put, October16, 13.5);

            ArchiveCompactionReport report = await this.CompactAsync(null);

            Assert.AreEqual(0, report.FailedGroups.Count, string.Join(Environment.NewLine, report.FailedGroups.Select(failure => failure.Exception.ToString())));
            string laterPath = Path.Combine(this.cache.CbboDirectory, LaterFile);
            CollectionAssert.AreEqual(callBefore, await BlocksOfAsync(laterPath, Call, 16));
            CollectionAssert.AreNotEqual(putBefore, await BlocksOfAsync(laterPath, Put, 16));
            Assert.AreEqual(6600.25, (await this.cache.ReadServedCbboAsync(Call, October16)).Single().Price);
            Assert.AreEqual(13.5, (await this.cache.ReadServedCbboAsync(Put, October16)).Single().Price, "the day file's records, not the copy's");
        }

        [TestMethod]
        public async Task Compact_RebuildMode_EncodesEveryDayAgain()
        {
            this.cache.SaveCbbo(Call, October16, 6600.25, 6600.5);
            await this.CompactAsync(ArchiveFormat.DbnPack);
            string firstPath = Path.Combine(this.cache.CbboDirectory, FirstFile);
            await RewriteDaysAsync(firstPath, WithUntransformedSlices);
            string[] callBefore = await BlocksOfAsync(firstPath, Call, 16);
            this.clock.Advance(TimeSpan.FromHours(1));

            ArchiveCompactionReport report = await this.CompactAsync(null, CompactionMode.Rebuild);

            Assert.AreEqual(1, report.GroupsCompacted);
            string[] callAfter = await BlocksOfAsync(Path.Combine(this.cache.CbboDirectory, LaterFile), Call, 16);
            Assert.AreEqual(callBefore[0], callAfter[0], "the header is the same DBN header");
            CollectionAssert.AreNotEqual(callBefore, callAfter, "a rebuild writes every day with the run's settings");
            CollectionAssert.AreEqual(new[] { 6600.25, 6600.5 }, (await this.cache.ReadServedCbboAsync(Call, October16)).Select(record => record.Price).ToArray());
        }

        [TestMethod]
        public async Task Compact_DaysOfAnotherSliceLength_AreEncodedAgain()
        {
            this.cache.SaveCbbo(Call, October16, 6600.25);
            await this.CompactAsync(ArchiveFormat.DbnPack);
            string firstPath = Path.Combine(this.cache.CbboDirectory, FirstFile);
            await RewriteDaysAsync(firstPath, WithUntransformedSlices, DbnPackSliceLength.Hour);
            string[] callBefore = await BlocksOfAsync(firstPath, Call, 16);
            this.clock.Advance(TimeSpan.FromHours(1));
            this.cache.SaveCbbo(Put, October16, 12.5);

            ArchiveCompactionReport report = await this.CompactAsync(null);

            Assert.AreEqual(0, report.FailedGroups.Count, string.Join(Environment.NewLine, report.FailedGroups.Select(failure => failure.Exception.ToString())));
            string laterPath = Path.Combine(this.cache.CbboDirectory, LaterFile);
            using(DbnPackReader reader = await DbnPackReader.OpenAsync(laterPath, CancellationToken.None))
            {
                Assert.AreEqual(DbnPackSliceLength.Day, reader.Index.SliceLength);
            }

            CollectionAssert.AreNotEqual(callBefore, await BlocksOfAsync(laterPath, Call, 16), "slices of an hour are not what a cbbo-1m file holds today");
            Assert.AreEqual(6600.25, (await this.cache.ReadServedCbboAsync(Call, October16)).Single().Price);
        }

        [TestMethod]
        [DataRow(ArchiveVerification.RecordsOrBlocks)]
        [DataRow(ArchiveVerification.EveryRecord)]
        public async Task Compact_CopiedBlockCorrupt_FailsTheGroupAndChangesNothing(ArchiveVerification verification)
        {
            this.cache.SaveCbbo(Call, October16, 6600.25, 6600.5);
            await this.CompactAsync(ArchiveFormat.DbnPack);
            await RewriteDaysAsync(Path.Combine(this.cache.CbboDirectory, FirstFile), WithCorruptSlices);
            this.clock.Advance(TimeSpan.FromHours(1));
            string dayFile = this.cache.SaveCbbo(Put, October16, 12.5);

            ArchiveCompactionReport report = await this.CompactAsync(null, configure: options => options.Verification = verification);

            Assert.AreEqual(1, report.FailedGroups.Count, "a copied block is decoded before the file is published");
            Assert.IsInstanceOfType<InvalidDataException>(report.FailedGroups.Single().Exception);
            CollectionAssert.AreEqual(new[] { FirstFile }, this.cache.CbboArchiveFileNames());
            Assert.IsTrue(File.Exists(dayFile));
        }

        [TestMethod]
        public async Task Compact_CopiedBlockCorruptCountsOnly_PublishesTheCopyAsItIs()
        {
            this.cache.SaveCbbo(Call, October16, 6600.25, 6600.5);
            await this.CompactAsync(ArchiveFormat.DbnPack);
            await RewriteDaysAsync(Path.Combine(this.cache.CbboDirectory, FirstFile), WithCorruptSlices);
            this.clock.Advance(TimeSpan.FromHours(1));
            this.cache.SaveCbbo(Put, October16, 12.5);

            ArchiveCompactionReport report = await this.CompactAsync(null, configure: options => options.Verification = ArchiveVerification.CountsOnly);

            Assert.AreEqual(0, report.FailedGroups.Count, "CountsOnly never decodes a copied day");
            CollectionAssert.AreEqual(new[] { LaterFile }, this.cache.CbboArchiveFileNames());
            Assert.AreEqual(12.5, (await this.cache.ReadServedCbboAsync(Put, October16)).Single().Price);
        }

        [TestMethod]
        [DataRow(ArchiveVerification.RecordsOrBlocks)]
        [DataRow(ArchiveVerification.EveryRecord)]
        public async Task Compact_CopiedSliceWrittenWithAnotherFlag_FailsTheGroup(ArchiveVerification verification)
        {
            // the same records and counts, so only the compare of the blocks with their source's finds it
            this.cache.SaveCbbo(Call, October16, 6600.25, 6600.5);
            await this.CompactAsync(ArchiveFormat.DbnPack);
            this.clock.Advance(TimeSpan.FromHours(1));
            this.cache.SaveCbbo(Put, October16, 12.5);
            ArchiveCompactorOptions options = this.cache.CreateOptions(this.clock);
            options.Verification = verification;
            DatabentoArchiveCompactor compactor = new(options);
            compactor.OnTemporaryFileWritten = path => RewriteDaysAsync(
                path,
                day => day.Symbol == Call ? day with { Slices = day.Slices.Select(slice => slice with { HoldsEarlierRecords = !slice.HoldsEarlierRecords }).ToList() } : day)
                .GetAwaiter()
                .GetResult();

            ArchiveCompactionReport report = await compactor.CompactAsync();

            ArchiveGroupFailure failure = report.FailedGroups.Single();
            Assert.IsInstanceOfType<InvalidDataException>(failure.Exception);
            StringAssert.Contains(failure.Exception.Message, "blocks it was copied from");
            CollectionAssert.AreEqual(new[] { FirstFile }, this.cache.CbboArchiveFileNames());
        }

        [TestMethod]
        public async Task Compact_CopyWithADayCheck_SummarizesTheCopiedDaysRecords()
        {
            this.cache.SaveCbbo(Call, October16, 6600.25, 6600.5);
            await this.CompactAsync(ArchiveFormat.DbnPack);
            string firstPath = Path.Combine(this.cache.CbboDirectory, FirstFile);
            await RewriteDaysAsync(firstPath, WithUntransformedSlices);
            string[] callBefore = await BlocksOfAsync(firstPath, Call, 16);
            this.clock.Advance(TimeSpan.FromHours(1));
            this.cache.SaveCbbo(Put, October16, 12.5);
            FakeArchiveDayCheck check = new();

            ArchiveCompactionReport report = await this.CompactAsync(null, configure: options => options.DayChecks = new[] { check });

            Assert.AreEqual(0, report.FailedGroups.Count, string.Join(Environment.NewLine, report.FailedGroups.Select(failure => failure.Exception.ToString())));
            (ArchiveDay day, IReadOnlyList<IRecord> records) = check.SummarizedDays.Single(summarized => summarized.Day.Symbol == Call);
            Assert.AreEqual(2L, day.RecordCount);
            CollectionAssert.AreEqual(new[] { 6600.25, 6600.5 }, records.Cast<ICbboRecord>().Select(record => record.Price).ToArray());
            CollectionAssert.AreEqual(callBefore, await BlocksOfAsync(Path.Combine(this.cache.CbboDirectory, LaterFile), Call, 16), "decoded for the check, still copied");
        }

        [TestMethod]
        public async Task GetCbbo1sAsync_RangeOfADayCompactedInSlices_ServesExactlyTheRecordsOfTheRange()
        {
            using(CachedClientFixture fixture = new())
            {
                DateTime day = CachedClientFixture.Day;
                int[] seconds = { 5, (14 * 60) + 59, 15 * 60, 20 * 60, 30 * 60, (13 * 3600) + (30 * 60) };
                fixture.Cache.SaveDayFile(CacheFixture.Opra, Schema.ConsolidatedBBO1Sec, Call, day, seconds.Select(second => Cbbo1SecAt(day.AddSeconds(second))).ToArray());
                ArchiveCompactorOptions options = fixture.Cache.CreateOptions(fixture.Clock);
                options.ArchiveFormat = ArchiveFormat.DbnPack;
                ArchiveCompactionReport report = await new DatabentoArchiveCompactor(options).CompactAsync();
                Assert.AreEqual(0, report.FailedGroups.Count, string.Join(Environment.NewLine, report.FailedGroups.Select(failure => failure.Exception.ToString())));
                Assert.AreEqual(1L, report.DayFilesAbsorbed);
                fixture.Databento.Respond = request => throw new InvalidOperationException("Databento asked for " + request.EndpointPath);

                using(CachedDatabentoClient client = fixture.CreateClient(change => change.Role = CacheRole.Offline))
                {
                    ICbboRecord[] quarter = await client.GetCbbo1sAsync(CacheFixture.Opra, new[] { Call }, new DateTimeOffset(day.AddMinutes(15)), new DateTimeOffset(day.AddMinutes(30)));
                    ICbboRecord[] whole = await client.GetCbbo1sAsync(CacheFixture.Opra, new[] { Call }, CachedClientFixture.DayStart, CachedClientFixture.DayEnd);

                    CollectionAssert.AreEqual(
                        new DateTime?[] { day.AddMinutes(15), day.AddMinutes(20) },
                        quarter.Select(record => record.TsReceivedUtc).ToArray(),
                        "slice 1 alone, trimmed to the range");
                    CollectionAssert.AreEqual(seconds.Select(second => (DateTime?)day.AddSeconds(second)).ToArray(), whole.Select(record => record.TsReceivedUtc).ToArray());
                }
            }
        }

        [TestMethod]
        public async Task Compact_ParquetVersionAndDbnPackSet_ConvertsItWithNoDayFiles()
        {
            this.cache.SaveCbbo(Call, October16, 6600.25, 6600.5);
            await this.CompactAsync(null);
            this.cache.SaveCbbo(Put, October16, 12.5);
            await this.CompactAsync(null, CompactionMode.Delta);
            Assert.AreEqual(2, this.cache.CbboArchiveFileNames().Length, "a full file and its delta");
            this.clock.Advance(TimeSpan.FromHours(1));

            ArchiveCompactionReport report = await this.CompactAsync(ArchiveFormat.DbnPack);

            Assert.AreEqual(1, report.GroupsCompacted);
            Assert.AreEqual(0L, report.DayFilesAbsorbed);
            Assert.AreEqual(2L, report.SymbolDaysWritten);
            CollectionAssert.AreEqual(new[] { LaterFile }, this.cache.CbboArchiveFileNames(), "the Parquet files it replaces are retired");
            CollectionAssert.AreEqual(new[] { 6600.25, 6600.5 }, (await this.cache.ReadServedCbboAsync(Call, October16)).Select(record => record.Price).ToArray());
            Assert.AreEqual(12.5, (await this.cache.ReadServedCbboAsync(Put, October16)).Single().Price);
        }

        [TestMethod]
        public async Task Compact_ConvertingGroupsWithNoDayFiles_PacesByTheArchiveBytesRead()
        {
            // a conversion rewrites every group, none with day files after an earlier compaction, so their archive files are its work
            this.cache.SaveCbbo(Call, October16, 6600.25, 6600.5, 6600.75);
            this.cache.SaveCbbo(SpyCall, October16, 1.25);
            await this.CompactAsync(null);
            this.clock.Advance(TimeSpan.FromHours(1));
            long spxw = this.ArchiveBytes("SPXW.OPT");
            long spy = this.ArchiveBytes("SPY.OPT");
            FakeProgress<ArchiveCompactionProgress> progress = new();

            await this.CompactAsync(ArchiveFormat.DbnPack, configure: options => options.Progress = progress);

            Assert.AreEqual(2, progress.Started().Count);
            Assert.AreEqual(0L, progress.Started()[1].PlannedDayFiles);
            Assert.AreEqual(spxw + spy, progress.Started()[0].PlannedBytes);
            Assert.AreEqual(0.0, progress.Started()[0].PercentDone);
            Assert.AreEqual(1, progress.Started()[1].GroupsFinished);
            Assert.AreEqual(spxw, progress.Started()[1].BytesDone);
            Assert.AreEqual(100.0 * spxw / (spxw + spy), progress.Started()[1].PercentDone, 1e-9);
            Assert.IsNotNull(progress.Started()[1].EstimatedRemaining, "the first group done gives the pace");
        }

        [TestMethod]
        public async Task Compact_ConvertingGroupsSomeWithDayFiles_PacesByEveryFileRead()
        {
            // each converted group reads its whole version, so a day file says little of what it costs
            this.cache.SaveCbbo(Call, October16, 6600.25);
            this.cache.SaveCbbo(SpyCall, October16, 1.25);
            await this.CompactAsync(null);
            string dayFile = this.cache.SaveCbbo(SpyCall, October15, 1.5);
            this.clock.Advance(TimeSpan.FromHours(1));
            long spxw = this.ArchiveBytes("SPXW.OPT");
            long spy = this.ArchiveBytes("SPY.OPT") + new FileInfo(dayFile).Length;
            FakeProgress<ArchiveCompactionProgress> progress = new();

            await this.CompactAsync(ArchiveFormat.DbnPack, configure: options => options.Progress = progress);

            Assert.AreEqual(2, progress.Started().Count);
            Assert.AreEqual(1L, progress.Started()[1].PlannedDayFiles);
            Assert.AreEqual(spxw + spy, progress.Started()[1].PlannedBytes);
            Assert.AreEqual(0, progress.Started()[0].DayFileCount, "the group without day files goes first");
            Assert.AreEqual(0L, progress.Started()[1].DayFilesDone);
            Assert.AreEqual(100.0 * spxw / (spxw + spy), progress.Started()[1].PercentDone, 1e-9, "no day file is done, but the first group's version is");
            Assert.IsNotNull(progress.Started()[1].EstimatedRemaining, "the first group done gives the pace");
        }

        [TestMethod]
        public async Task Compact_DbnPackAHandfulOfNewDayFiles_PacesByTheWholeFilesRebuilt()
        {
            // a DbnPack file has no delta: a group with one new day is rebuilt whole, so its file weighs in with its day files
            this.cache.SaveCbbo(Call, October16, 6600.25, 6600.5, 6600.75, 6601.0, 6601.25);
            this.cache.SaveCbbo(SpyCall, October16, 1.25);
            await this.CompactAsync(ArchiveFormat.DbnPack);
            string spxwDayFile = this.cache.SaveCbbo(Call, October15, 6599.5);
            string[] spyDayFiles =
            {
                this.cache.SaveCbbo(SpyCall, October15, 1.5),
                this.cache.SaveCbbo(SpyPut, October15, 2.5),
                this.cache.SaveCbbo(SpyPut, October16, 2.75),
            };
            this.clock.Advance(TimeSpan.FromHours(1));
            long spxw = this.ArchiveBytes("SPXW.OPT") + new FileInfo(spxwDayFile).Length;
            long spy = this.ArchiveBytes("SPY.OPT") + spyDayFiles.Sum(path => new FileInfo(path).Length);
            FakeProgress<ArchiveCompactionProgress> progress = new();

            await this.CompactAsync(null, configure: options => options.Progress = progress);

            Assert.AreEqual(2, progress.Started().Count);
            Assert.AreEqual(4L, progress.Started()[1].PlannedDayFiles);
            Assert.AreEqual(1L, progress.Started()[1].DayFilesDone);
            Assert.AreEqual(spxw + spy, progress.Started()[1].PlannedBytes);
            Assert.AreEqual(spxw, progress.Started()[1].BytesDone);
            Assert.AreEqual(100.0 * spxw / (spxw + spy), progress.Started()[1].PercentDone, 1e-9, "not 25%, one day file of four");
        }

        [TestMethod]
        public async Task Compact_DbnPackVersionAndParquetSet_ConvertsItBackAndKeepsFormatVersion4()
        {
            this.cache.SaveCbbo(Call, October16, 6600.25, 6600.5);
            await this.CompactAsync(ArchiveFormat.DbnPack);
            this.clock.Advance(TimeSpan.FromHours(1));

            ArchiveCompactionReport report = await this.CompactAsync(ArchiveFormat.Parquet);

            Assert.AreEqual(1, report.GroupsCompacted);
            CollectionAssert.AreEqual(new[] { "OPRA.PILLAR_cbbo-1m_SPXW.OPT_2026-10.UTC_20261119T031530.full.parquet" }, this.cache.CbboArchiveFileNames());
            CollectionAssert.AreEqual(new[] { 6600.25, 6600.5 }, (await this.cache.ReadServedCbboAsync(Call, October16)).Select(record => record.Price).ToArray());
            CacheMetadata metadata = CacheMetadata.Read(this.cache.Root);
            Assert.AreEqual(ArchiveFormat.Parquet, metadata.ArchiveFormat);
            Assert.AreEqual(CacheMetadata.DbnPack02FormatVersion, metadata.FormatVersion, "a cache that may hold DBNPK02 files keeps version 4");
        }

        [TestMethod]
        public async Task Compact_DryRunOfDbnPack_ChangesNeitherTheCacheNorItsMetadata()
        {
            this.cache.SaveCbbo(Call, October16, 6600.25);
            await this.CompactAsync(null);
            string[] before = this.cache.CacheFiles();
            string metadataBefore = File.ReadAllText(Path.Combine(this.cache.Root, CacheMetadata.FileName));

            ArchiveCompactionReport report = await this.CompactAsync(ArchiveFormat.DbnPack, configure: options => options.DryRun = true);

            Assert.AreEqual(1, report.GroupsCompacted, "the dry run converts the group, into its own folder");
            CollectionAssert.AreEqual(before, this.cache.CacheFiles());
            Assert.AreEqual(metadataBefore, File.ReadAllText(Path.Combine(this.cache.Root, CacheMetadata.FileName)));
            Assert.AreEqual(1, Directory.GetFiles(this.cache.DryRunFolder, "*" + ArchiveFileName.DbnPackExtension, SearchOption.AllDirectories).Length);
        }

        [TestMethod]
        [DataRow(DbnBlockOrder.BySymbolThenDay, Call, Put)]
        [DataRow(DbnBlockOrder.ByDayThenSymbol, Put, Call)]
        public async Task Compact_BlockOrder_FileHoldsItsDaysInThatOrder(DbnBlockOrder order, string first, string second)
        {
            this.cache.SaveCbbo(Call, October16, 6600.25);
            this.cache.SaveCbbo(Put, October15, 12.5);

            await this.CompactAsync(ArchiveFormat.DbnPack, configure: options => options.DbnBlockOrder = order);

            using(DbnPackReader reader = await DbnPackReader.OpenAsync(Path.Combine(this.cache.CbboDirectory, FirstFile), CancellationToken.None))
            {
                Assert.AreEqual(DbnPackArchive.ToDbnPackOrder(order), reader.Index.Order);
                CollectionAssert.AreEqual(new[] { first, second }, reader.Index.ListByOffset().Select(entry => entry.Symbol).ToArray());
            }
        }

        [TestMethod]
        public async Task Compact_EveryKindOfSchema_IsServedFromDbnPack()
        {
            DateTime received = new(2026, 10, 16, 13, 30, 0, DateTimeKind.Utc);
            this.cache.SaveDayFile(
                CacheFixture.Opra,
                Schema.Tcbbo,
                Call,
                October16,
                new TcbboRecordJson { Header = Header(RType.Tcbbo), Price = 12.5, Side = TradeAggressor.Buyer, TsReceivedUtc = received });
            this.cache.SaveDayFile(
                CacheFixture.Opra,
                Schema.Statistics,
                Call,
                October16,
                new StatisticsRecordJson { Header = Header(RType.Statistics), Price = double.NaN, Quantity = 321, TsReceivedUtc = received });
            this.cache.SaveDayFile(Datasets.XnasItch, Schema.Ohlcv1Day, "QQQ", October16, new OhlcvRecordJson { Header = Header(RType.Ohlcv1D), Close = 600.5 });
            this.cache.SaveDayFile(
                Datasets.DbixCore,
                Schema.Trades,
                "SPX",
                October16,
                new TradeRecordJson { Header = Header(RType.Mbp0), Price = 6600.5, Side = TradeAggressor.None, TsReceivedUtc = received });
            this.cache.SaveDayFile(
                Datasets.GlbxMdp3,
                Schema.Bbo1Min,
                "MNQZ6",
                October16,
                new BboRecordJson
                {
                    Header = Header(RType.Bbo1M),
                    Side = TradeAggressor.None,
                    TsReceivedUtc = received,
                    Levels = new[] { new Mbp1LevelJson { BidPrice = 21000.25, AskPrice = 21000.5 } },
                });

            ArchiveCompactionReport report = await this.CompactAsync(ArchiveFormat.DbnPack);

            Assert.AreEqual(5, report.GroupsCompacted);
            Assert.AreEqual(0, report.FailedGroups.Count);
            Assert.AreEqual(5, ArchiveFileName.ListArchiveFiles(this.cache.Root, SearchOption.AllDirectories).Count(path => path.EndsWith(ArchiveFileName.DbnPackExtension, StringComparison.Ordinal)));
            Assert.AreEqual(12.5, (await this.cache.ReadServedAsync(DayFileFormats.Tcbbo, CacheFixture.Opra, Call, October16)).Single().Price);
            Assert.AreEqual(321L, (await this.cache.ReadServedAsync(DayFileFormats.Statistics, CacheFixture.Opra, Call, October16)).Single().Quantity);
            Assert.AreEqual(600.5, (await this.cache.ReadServedAsync(DayFileFormats.Ohlcv1Day, Datasets.XnasItch, "QQQ", October16)).Single().Close);
            Assert.AreEqual(6600.5, (await this.cache.ReadServedAsync(DayFileFormats.Trades, Datasets.DbixCore, "SPX", October16)).Single().Price);
            Assert.AreEqual(21000.25, (await this.cache.ReadServedAsync(DayFileFormats.Bbo1Min, Datasets.GlbxMdp3, "MNQZ6", October16)).Single().Level.BidPrice);
        }

        [TestMethod]
        public async Task ReadSymbolDayAsync_Catalog_ServesTheDaysOfADbnPackFile()
        {
            this.cache.SaveCbbo(Call, October16, 6600.25, 6600.5);
            this.cache.SaveCbbo(Put, October16);
            await this.CompactAsync(ArchiveFormat.DbnPack);

            using(ArchiveCatalog catalog = new(this.clock, (path, ex) => Assert.Fail(Invariant($"{path}: {ex}")), NullLogger.Instance, 1L << 30))
            {
                CacheMonthFolder folder = new(this.cache.Root, CacheFixture.Opra, CacheFixture.Cbbo, 2026, 10, CacheMetadata.UtcCutoff);
                CollectionAssert.AreEqual(
                    new[] { 6600.25, 6600.5 },
                    (await catalog.ReadSymbolDayAsync(DayFileFormats.Cbbo1Min, folder, Call, October16, logServed: false)).Select(record => record.Price).ToArray());
                Assert.AreEqual(0, (await catalog.ReadSymbolDayAsync(DayFileFormats.Cbbo1Min, folder, Put, October16, logServed: false)).Length);
                Assert.IsNull(await catalog.ReadSymbolDayAsync(DayFileFormats.Cbbo1Min, folder, Call, October15, logServed: false));
                Assert.IsTrue(await catalog.ContainsSymbolDayAsync(DayFileFormats.Cbbo1Min, folder, Put, October16, strict: true));
                Assert.AreEqual(1, catalog.OpenFileCount);
            }
        }

        [TestMethod]
        public async Task Compact_OnlyNewDayFileUnreadable_LeavesTheDbnPackFileUnwritten()
        {
            this.cache.SaveCbbo(Call, October16, 6600.25);
            await this.CompactAsync(ArchiveFormat.DbnPack);
            this.clock.Advance(TimeSpan.FromHours(1));
            string unreadable = this.cache.WriteUnreadableCbbo(Put, October16);
            ArchiveCompactorOptions options = this.cache.CreateOptions(this.clock);
            options.ArchiveFormat = ArchiveFormat.DbnPack;
            DatabentoArchiveCompactor compactor = new(options);
            int written = 0;
            compactor.OnTemporaryFileWritten = _ => ++written;

            ArchiveCompactionReport report = await compactor.CompactAsync();

            Assert.AreEqual(0, written, "no file is written to publish nothing");
            Assert.AreEqual(1, report.UnreadableDayFiles.Count, "reported once");
            Assert.AreEqual(0, report.FullFilesWritten, "the month is not rewritten to publish nothing");
            CollectionAssert.AreEqual(new[] { FirstFile }, this.cache.CbboArchiveFileNames());
            Assert.IsTrue(File.Exists(unreadable));
            Assert.AreEqual(6600.25, (await this.cache.ReadServedCbboAsync(Call, October16)).Single().Price);
        }

        [TestMethod]
        public async Task Compact_RebuildModeWithAnUnreadableDayFile_RewritesTheDbnPackMonthAndLeavesTheDayFile()
        {
            this.cache.SaveCbbo(Call, October16, 6600.25);
            await this.CompactAsync(ArchiveFormat.DbnPack);
            this.clock.Advance(TimeSpan.FromHours(1));
            string unreadable = this.cache.WriteUnreadableCbbo(Put, October16);

            ArchiveCompactionReport report = await this.CompactAsync(null, CompactionMode.Rebuild);

            Assert.AreEqual(0, report.FailedGroups.Count);
            Assert.AreEqual(1, report.FullFilesWritten, "a rebuild rewrites the month without the unreadable day");
            Assert.AreEqual(0L, report.DayFilesAbsorbed);
            Assert.AreEqual(1, report.UnreadableDayFiles.Count, "reported once");
            CollectionAssert.AreEqual(new[] { LaterFile }, this.cache.CbboArchiveFileNames());
            Assert.IsTrue(File.Exists(unreadable));
            Assert.AreEqual(6600.25, (await this.cache.ReadServedCbboAsync(Call, October16)).Single().Price);
        }

        [TestMethod]
        public async Task ReadSymbolDayAsync_CorruptDbnPackFile_IsReportedUnreadableAndNotCached()
        {
            this.cache.SaveCbbo(Call, October16, 6600.25);
            await this.CompactAsync(ArchiveFormat.DbnPack);
            string path = Path.Combine(this.cache.CbboDirectory, FirstFile);
            byte[] bytes = File.ReadAllBytes(path);
            bytes[0] ^= 0xFF;
            File.WriteAllBytes(path, bytes);
            List<string> reported = new();

            using(ArchiveCatalog catalog = new(this.clock, (file, ex) => reported.Add(file), NullLogger.Instance, 1L << 30))
            {
                CacheMonthFolder folder = new(this.cache.Root, CacheFixture.Opra, CacheFixture.Cbbo, 2026, 10, CacheMetadata.UtcCutoff);
                Assert.IsNull(await catalog.ReadSymbolDayAsync(DayFileFormats.Cbbo1Min, folder, Call, October16, logServed: false));
            }

            CollectionAssert.AreEqual(new[] { path }, reported);
        }

        [TestMethod]
        public async Task Unpack_DbnPackFile_WritesItsDaysBackAsDayFiles()
        {
            this.cache.SaveCbbo(Call, October16, 6600.25, 6600.5);
            this.cache.SaveCbbo(Put, October16);
            await this.CompactAsync(ArchiveFormat.DbnPack);

            ArchiveUnpackReport report = await new DatabentoArchiveUnpacker(new ArchiveUnpackerOptions { CacheRoot = this.cache.Root }).UnpackAsync();

            Assert.AreEqual(2L, report.DayFilesWritten);
            Assert.AreEqual(0, this.cache.CbboArchiveFileNames().Length);
            string[] dayFiles = this.cache.DayFiles(this.cache.CbboDirectory);
            Assert.AreEqual(2, dayFiles.Length);
            CbboRecordDbn[][] days = await Task.WhenAll(dayFiles.Select(path => DayFile.ReadAsync(path, DayFileFormats.Cbbo1Min, CancellationToken.None)));
            CollectionAssert.AreEquivalent(new[] { 0, 2 }, days.Select(day => day.Length).ToArray());
            CollectionAssert.AreEqual(new[] { 6600.25, 6600.5 }, days.Single(day => day.Length == 2).Select(record => record.Price).ToArray());
            Assert.IsTrue(days.Single(day => day.Length == 2).All(record => record.Symbol == Call));
        }

        private static CbboRecordJson Cbbo1SecAt(DateTime receivedUtc)
        {
            CbboRecordJson record = CachedClientFixture.CbboAt(Call, receivedUtc);
            record.Header.RecordType = RType.Cbbo1S;
            return record;
        }

        private static CbboRecordJson Cbbo1SecAt(string symbol, DateTime receivedUtc)
        {
            CbboRecordJson record = CachedClientFixture.CbboAt(symbol, receivedUtc);
            record.Header.RecordType = RType.Cbbo1S;
            return record;
        }

        private static async Task<int> GetFormatVersionAsync(string path)
        {
            using(DbnPackReader reader = await DbnPackReader.OpenAsync(path, CancellationToken.None))
            {
                return reader.Index.FormatVersion;
            }
        }

        /// <summary>
        /// Rewrites a DbnPack file as a release before <c>DBNPK02</c> wrote it: the same metadata, order and days, a block a day
        /// </summary>
        private static async Task RewriteAsDbnPack01Async(string path)
        {
            List<DbnPack01Day> days = new();
            string metadata;
            DbnPackOrder order;
            using(DbnPackReader reader = await DbnPackReader.OpenAsync(path, CancellationToken.None))
            {
                metadata = reader.Index.Metadata;
                order = reader.Index.Order;
                foreach((string symbol, DbnPackEntry entry) in reader.Index.ListByOffset())
                {
                    days.Add(new DbnPack01Day(symbol, entry.Day, entry.RecordCount, DbnBlock.FromDbn(await reader.ReadDbnAsync(symbol, entry.Day, CancellationToken.None))));
                }
            }

            await using(FileStream stream = File.Create(path))
            {
                await DbnPackFile.WriteDbnPack01Async(stream, metadata, order, ToAsync(days), CancellationToken.None);
            }
        }

        /// <summary>
        /// Rewrites a <c>DBNPK02</c> file with each day's blocks changed, keeping its metadata, order and days, and its slice length unless another is given
        /// </summary>
        private static async Task RewriteDaysAsync(string path, Func<DbnPackDay, DbnPackDay> change, DbnPackSliceLength? sliceLength = null)
        {
            List<DbnPackDay> days = new();
            string metadata;
            DbnPackOrder order;
            using(DbnPackReader reader = await DbnPackReader.OpenAsync(path, CancellationToken.None))
            {
                metadata = reader.Index.Metadata;
                order = reader.Index.Order;
                sliceLength ??= reader.Index.SliceLength;
                foreach((string symbol, DbnPackEntry entry) in reader.Index.ListByOffset())
                {
                    days.Add(change(await reader.ReadDayAsync(symbol, entry.Day, CancellationToken.None)));
                }
            }

            await using(FileStream stream = File.Create(path))
            {
                await DbnPackFile.WriteAsync(stream, metadata, order, sliceLength.Value, ToAsync(days), CancellationToken.None);
            }
        }

        /// <summary>
        /// Encodes a day's slices again with no transform on any word: blocks that read the same, but that compaction never writes from the schema's table,
        /// so a copy of them is told from a new encoding
        /// </summary>
        private static DbnPackDay WithUntransformedSlices(DbnPackDay day)
        {
            DbnWordTransform[] none = new DbnWordTransform[DbnPackArchive.CbboWordTransforms.Length];
            return day with { Slices = day.Slices.Select(slice => slice with { Block = DbnBlock.EncodeWordTransformed(DbnBlock.Decode(slice.Block.Span), none) }).ToList() };
        }

        /// <summary>
        /// Writes each slice as plain zstd with its frame's magic number broken, so it no longer decodes
        /// </summary>
        private static DbnPackDay WithCorruptSlices(DbnPackDay day)
        {
            return day with
            {
                Slices = day.Slices.Select(slice =>
                {
                    byte[] block = DbnBlock.FromBytesAsTheyAre(DbnBlock.Decode(slice.Block.Span));
                    block[1] ^= 0xFF;
                    return slice with { Block = block };
                }).ToList(),
            };
        }

        /// <summary>
        /// Prices for a day of a record a minute that move enough for zstd's level to change the blocks it writes
        /// </summary>
        private static double[] VaryingPrices()
        {
            return Enumerable.Range(0, 600).Select(minute => 6600 + (((minute * 37) % 101) * 0.25)).ToArray();
        }

        /// <summary>
        /// Gets the blocks of <see cref="Call"/>'s statistics on October 16 in the cache's one statistics file, as hex
        /// </summary>
        private async Task<string[]> StatisticsBlocksAsync()
        {
            string path = ArchiveFileName.ListArchiveFiles(this.cache.Root, SearchOption.AllDirectories)
                .Single(file => file.Contains(Schema.Statistics, StringComparison.Ordinal) && file.EndsWith(ArchiveFileName.DbnPackExtension, StringComparison.Ordinal));
            return await BlocksOfAsync(path, Call, 16);
        }

        /// <summary>
        /// Gets a symbol-day's blocks in a <c>DBNPK02</c> file, as hex: its header block, then each slice's
        /// </summary>
        private static async Task<string[]> BlocksOfAsync(string path, string symbol, int day)
        {
            using(DbnPackReader reader = await DbnPackReader.OpenAsync(path, CancellationToken.None))
            {
                DbnPackDay blocks = await reader.ReadDayAsync(symbol, day, CancellationToken.None);
                return new[] { Convert.ToHexString(blocks.HeaderBlock.Span) }.Concat(blocks.Slices.Select(slice => Convert.ToHexString(slice.Block.Span))).ToArray();
            }
        }

        private static async IAsyncEnumerable<T> ToAsync<T>(IEnumerable<T> items)
        {
            foreach(T item in items)
            {
                await Task.Yield();
                yield return item;
            }
        }

        private static RecordHeaderJson Header(RType recordType)
        {
            return new RecordHeaderJson
            {
                RecordType = recordType,
                TsEventUtc = new DateTime(2026, 10, 16, 13, 30, 0, DateTimeKind.Utc),
            };
        }

        private string[] Cbbo1SecArchiveFiles()
        {
            return ArchiveFileName.ListArchiveFiles(this.cache.Root, SearchOption.AllDirectories)
                .Where(path => Path.GetFileName(path).Contains("_" + Schema.ConsolidatedBBO1Sec + "_", StringComparison.Ordinal))
                .ToArray();
        }

        /// <summary>
        /// Gets the bytes of a group's archive files in the October 2026 CBBO folder
        /// </summary>
        private long ArchiveBytes(string group)
        {
            return this.cache.CbboArchiveFileNames()
                .Where(name => name.Contains("_" + group + "_", StringComparison.Ordinal))
                .Sum(name => new FileInfo(Path.Combine(this.cache.CbboDirectory, name)).Length);
        }

        private Task<ArchiveCompactionReport> CompactAsync(ArchiveFormat? format, CompactionMode mode = CompactionMode.Auto, Action<ArchiveCompactorOptions> configure = null)
        {
            ArchiveCompactorOptions options = this.cache.CreateOptions(this.clock);
            options.ArchiveFormat = format;
            options.CompactionMode = mode;
            configure?.Invoke(options);
            return new DatabentoArchiveCompactor(options).CompactAsync();
        }
    }
}
