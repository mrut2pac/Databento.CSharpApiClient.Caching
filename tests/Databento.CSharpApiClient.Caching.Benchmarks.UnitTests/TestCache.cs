// Ignore Spelling: Cbbo Mbo

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;
using Databento.CSharpApiClient.DataModel.Json;

namespace Databento.CSharpApiClient.Caching.Benchmarks.UnitTests
{
    /// <summary>
    /// A cache of invented day files in a folder of its own under the temporary folder: OPRA 1-minute CBBO, CME 1-minute BBO and CME mbo, written as the cache saves a download.
    /// Every price, size and time is made up from the symbol and the day.
    /// </summary>
    internal sealed class TestCache : IDisposable
    {
        public const string Opra = Datasets.OpraPillar;

        public const string Globex = Datasets.GlbxMdp3;

        public TestCache()
        {
            this.Folder = Path.Combine(Path.GetTempPath(), "CachingBenchmarkTests_" + Guid.NewGuid().ToString("N"));
            this.Root = Path.Combine(this.Folder, "source");
            CacheMetadata.EnsureCreated(this.Root);
        }

        /// <summary>
        /// Gets the folder that holds the cache root and anything a test writes beside it.
        /// </summary>
        public string Folder { get; }

        /// <summary>
        /// Gets the cache root.
        /// </summary>
        public string Root { get; }

        /// <summary>
        /// Writes an option's day of 1-minute CBBO and returns its path
        /// </summary>
        public string WriteCbbo(string symbol, DateTime day, int records = 5)
        {
            return WriteAsync(this.Root, DayFileFormats.Cbbo1Min, Opra, symbol, day, CreateCbbo(symbol, day, records, RType.Cbbo1M, TimeSpan.FromMinutes(1))).GetAwaiter().GetResult();
        }

        /// <summary>
        /// Writes an option's day of 1-second CBBO, a record every <paramref name="step"/> from 13:30 UTC, and returns its path
        /// </summary>
        public string WriteCbbo1Sec(string symbol, DateTime day, int records, TimeSpan step)
        {
            return WriteAsync(this.Root, DayFileFormats.Cbbo1Sec, Opra, symbol, day, CreateCbbo(symbol, day, records, RType.Cbbo1S, step)).GetAwaiter().GetResult();
        }

        /// <summary>
        /// Writes a future's day of 1-minute BBO and returns its path
        /// </summary>
        public string WriteBbo(string symbol, DateTime day, int records = 5)
        {
            return WriteAsync(this.Root, DayFileFormats.Bbo1Min, Globex, symbol, day, CreateBbo(symbol, day, records)).GetAwaiter().GetResult();
        }

        /// <summary>
        /// Writes a future's day of mbo, a record every <paramref name="step"/> from 13:30 UTC, each received 10 seconds after its event, as the cache saves it: a <c>.dbnday</c> file.
        /// With a 10-second step the record of 13:59:50 is received at 14:00:00 exactly, so an hour's cut is tested on its boundary. Returns its path.
        /// </summary>
        public string WriteMbo(string symbol, DateTime day, int records, TimeSpan step)
        {
            return WriteAsync(this.Root, DayFileFormats.Mbo, Globex, symbol, day, CreateMbo(symbol, day, records, step)).GetAwaiter().GetResult();
        }

        /// <summary>
        /// Writes a future's day of mbo as zstd-compressed DBN, the extension of the other schemas, which the cache does not read for mbo. Returns its path.
        /// </summary>
        public string WriteMboAsDbnZst(string symbol, DateTime day, int records)
        {
            string folder = DayFileName.GetMonthDirectory(this.Root, Globex, DayFileFormats.Mbo.Schema, day.Year, day.Month);
            string path = DayFileName.GetPath(folder, symbol, day, CacheMetadata.UtcCutoff, DayFileName.Extension);
            MboRecordDbn[] converted = CreateMbo(symbol, day, records, TimeSpan.FromMinutes(1)).Select(record => DayFileFormats.Mbo.RecordSchema.ToRecord(record)).ToArray();
            DayFile.WriteAsync(path, DayFileFormats.Mbo, Globex, symbol, day, converted, false, CancellationToken.None).GetAwaiter().GetResult();
            return path;
        }

        /// <summary>
        /// Rewrites an mbo day file with its first record's size changed, the negative control of a read check
        /// </summary>
        public static async Task ChangeFirstMboSizeAsync(string path, string symbol, DateTime day)
        {
            MboRecordDbn[] records = await DayFile.ReadAsync(path, DayFileFormats.Mbo, CancellationToken.None);
            records[0].Size += 1;
            await DayFile.WriteAsync(path, DayFileFormats.Mbo, Globex, symbol, day, records, true, CancellationToken.None);
        }

        /// <summary>
        /// Rewrites a CBBO day file with its first record's bid size changed, the negative control of a read check
        /// </summary>
        public static async Task ChangeFirstBidSizeAsync(string path, string symbol, DateTime day)
        {
            CbboRecordDbn[] records = await DayFile.ReadAsync(path, DayFileFormats.Cbbo1Min, CancellationToken.None);
            records[0].BidSize += 1;
            await DayFile.WriteAsync(path, DayFileFormats.Cbbo1Min, Opra, symbol, day, records, true, CancellationToken.None);
        }

        /// <summary>
        /// Lists every file under a folder with its size, relative to it, for comparing a folder before and after
        /// </summary>
        public static string[] Snapshot(string folder)
        {
            return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                .Select(path => Invariant($"{Path.GetRelativePath(folder, path)} {new FileInfo(path).Length}"))
                .Order(StringComparer.Ordinal)
                .ToArray();
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(this.Folder, recursive: true);
            }
            catch(IOException)
            {
                // a temporary folder left behind is no test failure
            }
        }

        private static async Task<string> WriteAsync<TSource, TRecord>(string root, DayFileFormat<TSource, TRecord> format, string dataset, string symbol, DateTime day, IEnumerable<TSource> records)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            string folder = DayFileName.GetMonthDirectory(root, dataset, format.Schema, day.Year, day.Month);
            string path = DayFileName.GetPath(folder, symbol, day, CacheMetadata.UtcCutoff, DayFileName.GetExtension(format.Schema));
            TRecord[] converted = records.Select(record => format.RecordSchema.ToRecord(record)).ToArray();
            await DayFile.WriteAsync(path, format, dataset, symbol, day, converted, false, CancellationToken.None);
            return path;
        }

        private static IEnumerable<ICbboRecord> CreateCbbo(string symbol, DateTime day, int count, RType recordType, TimeSpan step)
        {
            int start = symbol.Sum(character => character) % 100;
            for(int index = 0; index < count; ++index)
            {
                DateTime minute = day.AddMinutes(810) + (step * index);
                yield return new CbboRecordJson
                {
                    Header = new RecordHeaderJson { RecordType = recordType, PublisherId = 30, InstrumentId = 1000 + (uint)start, TsEventUtc = minute },
                    TsReceivedUtc = minute,
                    Side = TradeAggressor.None,
                    Price = null,
                    Size = 0,
                    Flags = MessageInfoBits.Last,
                    Levels = new[]
                    {
                        new CbboLevel1RecordJson
                        {
                            BidPrice = 1.05 + start + index,
                            AskPrice = 1.15 + start + index,
                            BidSize = 10 + index,
                            AskSize = 20 + index,
                            BidPublisherId = 21,
                            AskPublisherId = 22,
                        },
                    },
                };
            }
        }

        private static IEnumerable<IMboRecord> CreateMbo(string symbol, DateTime day, int count, TimeSpan step)
        {
            int start = symbol.Sum(character => character) % 100;
            for(int index = 0; index < count; ++index)
            {
                DateTime time = day.AddMinutes(810) + (step * index);
                yield return new MboRecordJson
                {
                    Header = new RecordHeaderJson { RecordType = RType.Mbo, PublisherId = 1, InstrumentId = 3000 + (uint)start, TsEventUtc = time },
                    TsReceivedUtc = time.AddSeconds(10),
                    Price = 6000 + start + (0.25 * (index % 8)),
                    Size = 1 + (uint)(index % 5),
                    Action = index % 3 == 0 ? OrderBookAction.Add : OrderBookAction.Cancel,
                    Side = index % 2 == 0 ? TradeAggressor.Buyer : TradeAggressor.Seller,
                    Flags = MessageInfoBits.Last,
                    ChannelId = 1,
                    OrderId = 1000 + (ulong)index,
                    TsInDelta = 500,
                    Sequence = (uint)(100 + index),
                };
            }
        }

        private static IEnumerable<IBboRecord> CreateBbo(string symbol, DateTime day, int count)
        {
            int start = symbol.Sum(character => character) % 100;
            for(int index = 0; index < count; ++index)
            {
                DateTime minute = day.AddMinutes(index);
                yield return new BboRecordJson
                {
                    Header = new RecordHeaderJson { RecordType = RType.Bbo1M, PublisherId = 1, InstrumentId = 2000 + (uint)start, TsEventUtc = minute },
                    TsReceivedUtc = minute,
                    Side = TradeAggressor.None,
                    Price = 5000.25 + index,
                    Size = 1,
                    Flags = MessageInfoBits.Last,
                    Sequence = (uint)(100 + index),
                    Levels = new[]
                    {
                        new Mbp1LevelJson { BidPrice = 5000 + start + index, AskPrice = 5000.25 + start + index, BidSize = 3, AskSize = 4, BidCount = 1, AskCount = 2 },
                    },
                };
            }
        }
    }
}
