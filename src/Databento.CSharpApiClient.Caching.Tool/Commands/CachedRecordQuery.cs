using System;
using System.CommandLine;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.DataModel;

namespace Databento.CSharpApiClient.Caching.Tool.Commands
{
    /// <summary>
    /// What <c>show</c> and <c>export dbn</c> read: a symbol's cached records over UTC days, read the way the cached client reads them, from its day file, else the archive,
    /// through an offline client, which never downloads, needs no API key and takes no lock
    /// </summary>
    internal sealed class CachedRecordQuery
    {
        private CachedRecordQuery(string dataset, string schema, string symbol, DateOnly firstDay, DateOnly lastDay)
        {
            this.Dataset = dataset;
            this.Schema = schema;
            this.Symbol = symbol;
            this.FirstDay = firstDay;
            this.LastDay = lastDay;
        }

        public string Dataset { get; }

        public string Schema { get; }

        public string Symbol { get; }

        public DateOnly FirstDay { get; }

        public DateOnly LastDay { get; }

        /// <summary>
        /// Gets the range's start, the first day's midnight UTC.
        /// </summary>
        public DateTimeOffset StartUtc => new(this.FirstDay.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        /// <summary>
        /// Gets the range's end, exclusive: the midnight UTC after the last day.
        /// </summary>
        public DateTimeOffset EndUtc => new(this.LastDay.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        /// <summary>
        /// The arguments of a query, added to a command in their order
        /// </summary>
        internal sealed class Arguments
        {
            private readonly Argument<string> dataset = new("dataset") { Description = "The dataset, e.g. OPRA.PILLAR." };

            private readonly Argument<string> schema = new("schema")
            {
                Description = "The schema: cbbo-1s, cbbo-1m, bbo-1s, bbo-1m, tcbbo, tbbo, trades, ohlcv-1s, ohlcv-1m, ohlcv-1h, ohlcv-1d, statistics, imbalance or status.",
            };

            private readonly Argument<string> symbol = new("symbol") { Description = "The raw symbol, quoted when it holds spaces, e.g. \"SPXW  250908C06475000\"." };

            private readonly Argument<string> firstDay = new("first-day") { Description = "The first UTC day, yyyy-MM-dd." };

            private readonly Argument<string> lastDay = new("last-day")
            {
                Description = "The last UTC day, yyyy-MM-dd, inclusive. Default: the first day.",
                Arity = ArgumentArity.ZeroOrOne,
            };

            public void AddTo(Command command)
            {
                command.Arguments.Add(this.dataset);
                command.Arguments.Add(this.schema);
                command.Arguments.Add(this.symbol);
                command.Arguments.Add(this.firstDay);
                command.Arguments.Add(this.lastDay);
            }

            /// <summary>
            /// Reads the query from a parsed command line
            /// </summary>
            /// <exception cref="UsageException">A day is not a day, or the last is before the first</exception>
            public CachedRecordQuery Parse(ParseResult parseResult)
            {
                DateOnly first = CommandText.ParseDay(parseResult.GetValue(this.firstDay), "first-day");
                DateOnly last = parseResult.GetValue(this.lastDay) == null ? first : CommandText.ParseDay(parseResult.GetValue(this.lastDay), "last-day");
                if(last < first)
                {
                    throw new UsageException(Invariant($"last-day {last:yyyy-MM-dd} is before first-day {first:yyyy-MM-dd}."));
                }

                return new CachedRecordQuery(parseResult.GetValue(this.dataset), parseResult.GetValue(this.schema), parseResult.GetValue(this.symbol), first, last);
            }
        }

        /// <summary>
        /// Reads the records, in time order
        /// </summary>
        /// <param name="cacheRoot">The cache root</param>
        /// <param name="error">Where the days not cached are named</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The records, or <c>null</c> when a day of the range is not cached, once it is named</returns>
        /// <exception cref="UsageException">The schema is none the cache keeps</exception>
        public async Task<IRecord[]> ReadAsync(string cacheRoot, TextWriter error, CancellationToken cancellationToken)
        {
            try
            {
                return await this.ReadCachedAsync(cacheRoot, cancellationToken).ConfigureAwait(false);
            }
            catch(NotCachedException ex)
            {
                string missing = string.Join(
                    ", ",
                    ex.MissingDays
                        .SelectMany(days => days)
                        .Order()
                        .Take(10)
                        .Select(day => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
                string more = ex.MissingDayCount > 10 ? Invariant($" and {ex.MissingDayCount - 10:N0} more") : string.Empty;
                error.WriteLine(Invariant($"Not cached: {ex.MissingDayCount:N0} day(s) of the range, {missing}{more}."));
                return null;
            }
        }

        /// <summary>
        /// Writes a file, refusing one already there unless it may be replaced, and deleting what it wrote when the write fails, so no partial file is left
        /// </summary>
        /// <exception cref="UsageException">The file is there, and may not be replaced</exception>
        public static async Task WriteOutputFileAsync(ToolContext context, string path, bool replace, Func<FileStream, Task> writeAsync)
        {
            string fullPath = Path.GetFullPath(path, context.CurrentDirectory);
            if(!replace && File.Exists(fullPath))
            {
                throw new UsageException(Invariant($"{fullPath} is there: give --force to replace it."));
            }

            try
            {
                FileStream fileStream = new(fullPath, replace ? FileMode.Create : FileMode.CreateNew, FileAccess.Write);
                await using(fileStream.ConfigureAwait(false))
                {
                    await writeAsync(fileStream).ConfigureAwait(false);
                }
            }
            catch(Exception)
            {
                File.Delete(fullPath);
                throw;
            }
        }

        private async Task<IRecord[]> ReadCachedAsync(string cacheRoot, CancellationToken cancellationToken)
        {
            using(CachedDatabentoClient client = new(new CachedDatabentoClientOptions { CacheRoot = cacheRoot, Role = CacheRole.Offline }))
            {
                const CacheMode CacheOnly = CacheMode.CacheOnly;
                string dataset = this.Dataset;
                string symbol = this.Symbol;
                DateTimeOffset startUtc = this.StartUtc;
                DateTimeOffset endUtc = this.EndUtc;
                return this.Schema switch
                {
                    "cbbo-1s" => await client.GetCbbo1sAsync(dataset, symbol, startUtc, endUtc, CacheOnly, cancellationToken).ConfigureAwait(false),
                    "cbbo-1m" => await client.GetCbbo1mAsync(dataset, symbol, startUtc, endUtc, CacheOnly, cancellationToken).ConfigureAwait(false),
                    "bbo-1s" => await client.GetBbo1sAsync(dataset, symbol, startUtc, endUtc, CacheOnly, cancellationToken).ConfigureAwait(false),
                    "bbo-1m" => await client.GetBbo1mAsync(dataset, symbol, startUtc, endUtc, CacheOnly, cancellationToken).ConfigureAwait(false),
                    "tcbbo" => await client.GetTcbboAsync(dataset, symbol, startUtc, endUtc, CacheOnly, cancellationToken).ConfigureAwait(false),
                    "trades" => await client.GetTradesAsync(dataset, symbol, startUtc, endUtc, CacheOnly, cancellationToken).ConfigureAwait(false),
                    "ohlcv-1s" => await client.GetOhlcv1sAsync(dataset, symbol, startUtc, endUtc, CacheOnly, cancellationToken).ConfigureAwait(false),
                    "ohlcv-1m" => await client.GetOhlcv1mAsync(dataset, symbol, startUtc, endUtc, CacheOnly, cancellationToken).ConfigureAwait(false),
                    "ohlcv-1h" => await client.GetOhlcv1hAsync(dataset, symbol, startUtc, endUtc, CacheOnly, cancellationToken).ConfigureAwait(false),
                    "ohlcv-1d" => await client.GetOhlcv1dAsync(dataset, symbol, startUtc, endUtc, CacheOnly, cancellationToken).ConfigureAwait(false),
                    "statistics" => await client.GetStatisticsAsync(dataset, symbol, startUtc, endUtc, CacheOnly, cancellationToken).ConfigureAwait(false),
                    "tbbo" => await client.GetTbboAsync(dataset, symbol, startUtc, endUtc, CacheOnly, cancellationToken).ConfigureAwait(false),
                    "imbalance" => await client.GetImbalanceAsync(dataset, symbol, startUtc, endUtc, CacheOnly, cancellationToken).ConfigureAwait(false),
                    "status" => await client.GetStatusAsync(dataset, symbol, startUtc, endUtc, CacheOnly, cancellationToken).ConfigureAwait(false),
                    _ => throw new UsageException(Invariant($"The cache keeps no schema {this.Schema}: give one of the schemas the command's --help lists.")),
                };
            }
        }
    }
}
