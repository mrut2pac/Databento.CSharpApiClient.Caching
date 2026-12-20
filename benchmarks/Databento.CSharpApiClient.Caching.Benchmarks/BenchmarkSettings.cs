using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

using Databento.CSharpApiClient.Caching.Archive.DbnPack;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// What a benchmark run generates and measures, read from <c>benchmark.json</c>. Every step reads the same file, so a later step finds the data an earlier one made.
    /// </summary>
    internal sealed class BenchmarkSettings
    {
        /// <summary>
        /// Gets or sets the folder everything is written under: the cache, the backups, the restored copy and the results.
        /// </summary>
        public string WorkFolder { get; set; }

        /// <summary>
        /// Gets or sets the first UTC day generated.
        /// </summary>
        public DateTime StartDate { get; set; }

        /// <summary>
        /// Gets or sets the last UTC day generated, inclusive.
        /// </summary>
        public DateTime EndDate { get; set; }

        /// <summary>
        /// Gets or sets how many day files are written at once while seeding.
        /// </summary>
        public int Parallelism { get; set; } = 8;

        /// <summary>
        /// Gets or sets the compactor's <see cref="ArchiveCompactorOptions.MaxParallelGroups"/>.
        /// </summary>
        public int MaxParallelGroups { get; set; } = 8;

        /// <summary>
        /// Gets or sets how many symbol-days the random query pass reads.
        /// </summary>
        public int RandomQueries { get; set; } = 2000;

        /// <summary>
        /// Gets or sets how many symbol-days the sequential query pass reads.
        /// </summary>
        public int SequentialQueries { get; set; } = 2000;

        /// <summary>
        /// Gets or sets how many hours each query pass of an order-book schema reads, random and sequential alike: an hour of a front-month mbo day holds far more records
        /// than a day of quotes.
        /// </summary>
        public int OrderBookQueries { get; set; } = 200;

        /// <summary>
        /// Gets or sets the numbers of concurrent readers each query pass is run with.
        /// </summary>
        public int[] QueryParallelism { get; set; } = { 1, 8 };

        /// <summary>
        /// Gets or sets the cached client's <see cref="CachedDatabentoClientOptions.ArchiveIndexMemoryBudget"/> for the query passes, MiB; optional, the client's default when not set.
        /// </summary>
        public int? ArchiveMemoryBudgetMiB { get; set; }

        /// <summary>
        /// Gets or sets the format the compact step writes, <c>Parquet</c> or <c>DbnPack</c>; optional, the compactor's default when not set.
        /// </summary>
        public ArchiveFormat? ArchiveFormat { get; set; }

        /// <summary>
        /// Gets or sets the seed every random choice derives from, so two runs with the same settings generate and query the same data.
        /// </summary>
        public int Seed { get; set; } = 1;

        /// <summary>
        /// Gets or sets the most responses of each shape the transport step sends for each dataset and schema; 1,000 by default.
        /// </summary>
        public int TransportResponses { get; set; } = 1000;

        /// <summary>
        /// Gets or sets the zstd levels the transport step compresses a response's stream at, distinct, from 1 to 19, and holding 3, the level its tables compare with; 3, 9 and 19 by default.
        /// </summary>
        public int[] TransportLevels { get; set; } = { 3, 9, 19 };

        /// <summary>
        /// Gets or sets a description of the disk <see cref="WorkFolder"/> is on, such as its make and kind, for the report; optional.
        /// </summary>
        public string Disk { get; set; }

        /// <summary>
        /// Gets or sets the instruments generated.
        /// </summary>
        public List<InstrumentSettings> Instruments { get; set; } = new List<InstrumentSettings>();

        /// <summary>
        /// Gets or sets an existing cache to measure on instead of generated data, day files or compacted; optional. The run imports a copy of it and never changes it;
        /// <see cref="StartDate"/>, <see cref="EndDate"/> and <see cref="Instruments"/> are then left out.
        /// </summary>
        public string SourceCache { get; set; }

        /// <summary>
        /// Gets whether the run measures a copy of <see cref="SourceCache"/> rather than generated data.
        /// </summary>
        public bool IsRealCache => !string.IsNullOrWhiteSpace(this.SourceCache);

        /// <summary>
        /// Gets the day files a run on a real cache imports, every read checked against them; the cache the steps measure starts as a copy.
        /// </summary>
        public string ReferenceRoot => Path.Combine(this.WorkFolder, "reference");

        /// <summary>
        /// Gets the cache the seed or the import writes and the queries read.
        /// </summary>
        public string CacheRoot => Path.Combine(this.WorkFolder, "cache");

        /// <summary>
        /// Gets the folder backups are written to.
        /// </summary>
        public string BackupFolder => Path.Combine(this.WorkFolder, "backups");

        /// <summary>
        /// Gets the staging folder backup and restore use.
        /// </summary>
        public string StagingFolder => Path.Combine(this.WorkFolder, "staging");

        /// <summary>
        /// Gets the cache a restore writes.
        /// </summary>
        public string RestoredRoot => Path.Combine(this.WorkFolder, "restored");

        /// <summary>
        /// Gets the folder the export step writes its Parquet exports into, one subfolder each.
        /// </summary>
        public string ExportFolder => Path.Combine(this.WorkFolder, "export");

        /// <summary>
        /// Gets or sets the run the steps' results belong to, which names its folder under <see cref="ResultsRoot"/>; set from the command line, not the settings file.
        /// </summary>
        [JsonIgnore]
        public string RunName { get; set; }

        /// <summary>
        /// Gets the folder that holds one folder of results per run, so earlier runs' results and reports are kept.
        /// </summary>
        public string ResultsRoot => Path.Combine(this.WorkFolder, "results");

        /// <summary>
        /// Gets the folder this run's step results and report are written to.
        /// </summary>
        public string ResultsFolder => Path.Combine(this.ResultsRoot, this.RunName ?? throw new InvalidOperationException("No run is chosen."));

        /// <summary>
        /// Reads and checks the settings
        /// </summary>
        /// <exception cref="InvalidDataException">A setting is missing or out of range</exception>
        public static BenchmarkSettings Read(string path)
        {
            JsonSerializerOptions options = new()
            {
                ReadCommentHandling = JsonCommentHandling.Skip,
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
                Converters = { new JsonStringEnumConverter() },
            };
            BenchmarkSettings settings;
            try
            {
                settings = JsonSerializer.Deserialize<BenchmarkSettings>(File.ReadAllText(path), options);
            }
            catch(JsonException ex)
            {
                throw new InvalidDataException(Invariant($"{path} cannot be read: {ex.Message}"), ex);
            }

            if(settings == null || string.IsNullOrWhiteSpace(settings.WorkFolder))
            {
                throw new InvalidDataException(Invariant($"Set WorkFolder in {path}: the folder everything is written under."));
            }

            if(settings.IsRealCache)
            {
                if(settings.StartDate != default || settings.EndDate != default || settings.Instruments?.Count > 0)
                {
                    throw new InvalidDataException("A run on SourceCache takes its days and symbols from the cache: leave StartDate, EndDate and Instruments out.");
                }

                // the work folder's data is deleted by all --clean and written by every step, so it must hold no part of the source
                string source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(settings.SourceCache));
                string work = Path.TrimEndingDirectorySeparator(Path.GetFullPath(settings.WorkFolder));
                if(IsSameOrInside(source, work) || IsSameOrInside(work, source))
                {
                    throw new InvalidDataException(Invariant($"SourceCache {source} and WorkFolder {work} overlap: put the work folder beside the source, never in it or around it."));
                }
            }
            else
            {
                CheckSynthetic(settings);
            }

            if(settings.Parallelism < 1
                || settings.MaxParallelGroups < 1
                || settings.QueryParallelism == null
                || settings.QueryParallelism.Length == 0
                || settings.QueryParallelism.Any(count => count < 1))
            {
                throw new InvalidDataException("Parallelism, MaxParallelGroups and every QueryParallelism must be at least 1.");
            }

            if(settings.RandomQueries < 1 || settings.SequentialQueries < 1 || settings.OrderBookQueries < 1)
            {
                throw new InvalidDataException("RandomQueries, SequentialQueries and OrderBookQueries must be at least 1.");
            }

            if(settings.TransportResponses < 1
                || settings.TransportLevels == null
                || !settings.TransportLevels.Contains(DbnBlock.CompressionLevel)
                || settings.TransportLevels.Any(level => level < DbnBlock.MinCompressionLevel || level > DbnBlock.MaxCompressionLevel)
                || settings.TransportLevels.Distinct().Count() != settings.TransportLevels.Length)
            {
                throw new InvalidDataException(Invariant($"TransportResponses must be at least 1, and TransportLevels distinct zstd levels from {DbnBlock.MinCompressionLevel} to ")
                    + Invariant($"{DbnBlock.MaxCompressionLevel} that hold {DbnBlock.CompressionLevel}, the level the transport tables compare with."));
            }

            if(settings.ArchiveMemoryBudgetMiB < 1)
            {
                throw new InvalidDataException("ArchiveMemoryBudgetMiB must be at least 1 when set.");
            }

            return settings;
        }

        /// <summary>
        /// Tells whether a full path is a folder or inside it, case-insensitively on Windows, whose paths are
        /// </summary>
        private static bool IsSameOrInside(string path, string folder)
        {
            StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return string.Equals(path, folder, comparison) || path.StartsWith(folder + Path.DirectorySeparatorChar, comparison);
        }

        /// <summary>
        /// Checks the settings of a run on generated data: its days and its instruments
        /// </summary>
        /// <exception cref="InvalidDataException">A setting is missing or out of range</exception>
        private static void CheckSynthetic(BenchmarkSettings settings)
        {
            if(settings.StartDate == default || settings.EndDate == default)
            {
                throw new InvalidDataException("StartDate and EndDate must both be set.");
            }

            if(settings.EndDate < settings.StartDate)
            {
                throw new InvalidDataException(Invariant($"EndDate {settings.EndDate:yyyy-MM-dd} is before StartDate {settings.StartDate:yyyy-MM-dd}."));
            }

            if(settings.Instruments == null || settings.Instruments.Count == 0 || settings.Instruments.Any(instrument => instrument == null))
            {
                throw new InvalidDataException("At least one instrument is needed.");
            }

            string repeated = settings.Instruments.GroupBy(instrument => instrument.Root, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1)
                .Select(group => group.Key)
                .FirstOrDefault();
            if(repeated != null)
            {
                throw new InvalidDataException(Invariant($"Root {repeated} is listed twice: each instrument needs its own root."));
            }

            settings.StartDate = DateTime.SpecifyKind(settings.StartDate.Date, DateTimeKind.Utc);
            settings.EndDate = DateTime.SpecifyKind(settings.EndDate.Date, DateTimeKind.Utc);
            foreach(InstrumentSettings instrument in settings.Instruments)
            {
                instrument.Check();
            }
        }
    }
}
