using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.DataModel;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// The symbol-days of a cache of day files, listed from their names, by dataset and schema: what a run on a real cache picks its queries from, and the day files each read is checked against
    /// </summary>
    internal sealed class RealCache
    {
        /// <summary>
        /// The longest run of neighboring symbols a sequential pass reads, as the synthetic passes read
        /// </summary>
        public const int SequentialRunLength = 200;

        private readonly Dictionary<SymbolDay, string> paths;

        private RealCache(IReadOnlyList<SchemaGroup> groups, Dictionary<SymbolDay, string> paths)
        {
            this.Groups = groups;
            this.paths = paths;
        }

        /// <summary>
        /// Gets the cache's datasets and schemas, in name order, each with its symbol-days.
        /// </summary>
        public IReadOnlyList<SchemaGroup> Groups { get; }

        /// <summary>
        /// Gets the number of symbol-days listed.
        /// </summary>
        public int SymbolDayCount => this.paths.Count;

        /// <summary>
        /// Lists the day files of a cache root, of every schema the cached client serves; any other file, an archive file or a day file outside the folder its name puts it in included, is left out
        /// </summary>
        /// <exception cref="InvalidDataException">The folder holds no cache: it has no metadata</exception>
        public static RealCache List(string root)
        {
            if(!File.Exists(Path.Combine(root, CacheMetadata.FileName)))
            {
                throw new InvalidDataException(Invariant($"{root} is no cache: it has no {CacheMetadata.FileName}."));
            }

            string cutoff = CacheMetadata.Read(root).DayCutoff;
            Dictionary<SymbolDay, string> paths = new();
            List<SchemaGroup> groups = new();
            foreach(string datasetFolder in Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal))
            {
                foreach(string schemaFolder in Directory.EnumerateDirectories(datasetFolder).Order(StringComparer.Ordinal))
                {
                    string dataset = Path.GetFileName(datasetFolder);
                    string schema = Path.GetFileName(schemaFolder);
                    if(!RecordSchema.TryGet(schema, out _))
                    {
                        continue;
                    }

                    List<SymbolDay> symbolDays = new();
                    foreach(string path in Directory.EnumerateFiles(schemaFolder, "*", SearchOption.AllDirectories))
                    {
                        string name = Path.GetFileName(path);
                        if(!DayFileName.TryParse(name, cutoff, out string symbol, out DateTime day))
                        {
                            continue;
                        }

                        // the cache reads a day file only from the folder its name puts it in, and with its schema's extension, so one anywhere else or of the other is not part of what it serves
                        string monthFolder = DayFileName.GetMonthDirectory(root, dataset, schema, day.Year, day.Month);
                        string expected = DayFileName.GetPath(monthFolder, symbol, day, cutoff, DayFileName.GetExtension(schema));
                        if(!string.Equals(Path.GetFullPath(expected), Path.GetFullPath(path), StringComparison.Ordinal))
                        {
                            continue;
                        }

                        SymbolDay symbolDay = new(dataset, schema, symbol, DateTime.SpecifyKind(day, DateTimeKind.Utc));
                        paths.Add(symbolDay, path);
                        symbolDays.Add(symbolDay);
                    }

                    if(symbolDays.Count > 0)
                    {
                        groups.Add(new SchemaGroup(dataset, schema, symbolDays.OrderBy(symbolDay => symbolDay.Day).ThenBy(symbolDay => symbolDay.Symbol, StringComparer.Ordinal).ToArray()));
                    }
                }
            }

            return new RealCache(groups, paths);
        }

        /// <summary>
        /// Picks symbol-days at random, each as likely as any other, the same ones for the same seed
        /// </summary>
        public static List<SymbolDay> PickRandom(IReadOnlyList<SymbolDay> symbolDays, int count, int seed)
        {
            Random random = new(seed);
            List<SymbolDay> picked = new(count);
            while(picked.Count < count)
            {
                picked.Add(symbolDays[random.Next(symbolDays.Count)]);
            }

            return picked;
        }

        /// <summary>
        /// Picks runs of up to <see cref="SequentialRunLength"/> neighboring symbol-days, each from a symbol-day picked at random through the symbols after it that day, in the list's order,
        /// the same ones for the same seed
        /// </summary>
        /// <param name="symbolDays">The symbol-days, by day then symbol, as <see cref="SchemaGroup.SymbolDays"/> lists them</param>
        /// <param name="count">How many to pick</param>
        /// <param name="seed">The seed of the choice</param>
        public static List<SymbolDay> PickSequential(IReadOnlyList<SymbolDay> symbolDays, int count, int seed)
        {
            Random random = new(seed);
            List<SymbolDay> picked = new(count);
            while(picked.Count < count)
            {
                int first = random.Next(symbolDays.Count);
                int longest = Math.Min(SequentialRunLength, count - picked.Count);
                for(int index = first; index < symbolDays.Count && index - first < longest && symbolDays[index].Day == symbolDays[first].Day; ++index)
                {
                    picked.Add(symbolDays[index]);
                }
            }

            return picked;
        }

        /// <summary>
        /// Gets the day file a symbol-day was listed from
        /// </summary>
        public string PathOf(SymbolDay symbolDay)
        {
            return this.paths[symbolDay];
        }

        /// <summary>
        /// Reads a symbol-day's records from its day file directly, past the cached client: what a read of it must return
        /// </summary>
        public Task<IRecord[]> ReadExpectedAsync(SymbolDay symbolDay, CancellationToken cancellationToken)
        {
            return RecordSchema.Get(symbolDay.Schema).ReadDayFileAsync(this.PathOf(symbolDay), cancellationToken);
        }

        /// <summary>
        /// Reads an hour of a symbol-day's records from its day file directly, past the cached client: what a stream of the hour must return
        /// </summary>
        public Task<IRecord[]> ReadExpectedHourAsync(SymbolHour hour, CancellationToken cancellationToken)
        {
            return RecordSchema.Get(hour.SymbolDay.Schema).ReadDayFileHourAsync(this.PathOf(hour.SymbolDay), hour, cancellationToken);
        }
    }
}
