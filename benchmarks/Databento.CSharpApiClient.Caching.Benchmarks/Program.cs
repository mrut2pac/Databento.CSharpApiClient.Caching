using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// Runs the benchmark steps on synthetic data, or on a copy of an existing cache: <c>seed</c> (or <c>import</c>), <c>query</c>, <c>compact</c>, <c>query</c> again, <c>backup</c>, <c>restore</c>,
    /// <c>verify</c>, <c>unpack</c>, <c>unpacked</c> and <c>report</c>, one per call or all of them with <c>all</c>; and, not part of <c>all</c>, <c>rebuild</c>, which compacts again in Rebuild mode,
    /// <c>export</c> and, on a real cache, <c>transport</c>. No step calls Databento.
    /// </summary>
    internal static class Program
    {
        private const string Usage = "Usage: Databento.CSharpApiClient.Caching.Benchmarks <seed|import|query|compact|rebuild|backup|restore|verify|unpack|unpacked|export|transport|report|all> "
            + "[--settings benchmark.json] [--run <name>] [--clean]";

        /// <summary>
        /// Name of a run started without <c>--run</c>: its UTC start time, so runs sort in the order they started
        /// </summary>
        private const string RunNameFormat = "yyyyMMdd'T'HHmmss";

        public static async Task<int> Main(string[] args)
        {
            if(args.Length == 0)
            {
                Console.WriteLine(Usage);
                return 1;
            }

            int settingsAt = Array.IndexOf(args, "--settings");
            string settingsPath = settingsAt >= 0 && settingsAt + 1 < args.Length ? args[settingsAt + 1] : Path.Combine(AppContext.BaseDirectory, "benchmark.json");
            string command = args[0].ToLowerInvariant();
            int runAt = Array.IndexOf(args, "--run");
            BenchmarkSettings settings;
            try
            {
                settings = BenchmarkSettings.Read(settingsPath);
                settings.RunName = ChooseRun(settings, command, runAt >= 0 && runAt + 1 < args.Length ? args[runAt + 1] : null);
                if(command == "all")
                {
                    PrepareDataFolders(settings, args.Contains("--clean"));
                }
            }
            catch(InvalidDataException ex)
            {
                Console.WriteLine(ex.Message);
                return 1;
            }

            Console.WriteLine(Invariant($"Run {settings.RunName}: results in {settings.ResultsFolder}"));
            SyntheticMarket market = settings.IsRealCache ? null : new SyntheticMarket(settings);

            // a benchmark should not take the machine from its owner
            using(Process current = Process.GetCurrentProcess())
            {
                current.PriorityClass = ProcessPriorityClass.BelowNormal;
            }

            using CancellationTokenSource cancel = new();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cancel.Cancel();
            };

            try
            {
                string first = settings.IsRealCache ? "import" : "seed";
                string[] steps = command == "all" ? new[] { first, "query", "compact", "query", "backup", "restore", "verify", "unpack", "unpacked", "report" } : new[] { command };
                foreach(string step in steps)
                {
                    await RunStepAsync(step, settings, market, cancel.Token).ConfigureAwait(false);
                }

                return 0;
            }
            catch(OperationCanceledException)
            {
                Console.WriteLine("Canceled.");
                return 2;
            }
        }

        /// <summary>
        /// Chooses the run a command's results go to: the one named, else a new one for <c>all</c>, <c>seed</c> and <c>import</c>, which start a benchmark, else the latest run by name,
        /// so steps run one at a time add to the run they continue
        /// </summary>
        /// <exception cref="InvalidDataException">The name is no plain folder name, or a step continues a run when there is none</exception>
        private static string ChooseRun(BenchmarkSettings settings, string command, string named)
        {
            if(named != null)
            {
                if(named.Length == 0 || named.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || named == "." || named == "..")
                {
                    throw new InvalidDataException(Invariant($"--run {named} is no folder name."));
                }

                return named;
            }

            if(command == "all" || command == "seed" || command == "import")
            {
                return DateTime.UtcNow.ToString(RunNameFormat, CultureInfo.InvariantCulture);
            }

            string latest = Directory.Exists(settings.ResultsRoot)
                ? Directory.EnumerateDirectories(settings.ResultsRoot).Select(Path.GetFileName).Order(StringComparer.Ordinal).LastOrDefault()
                : null;
            return latest ?? throw new InvalidDataException(Invariant($"{settings.ResultsRoot} holds no run for {command} to continue: start one with seed, import or all, or name one with --run."));
        }

        /// <summary>
        /// Makes sure <c>all</c> starts on no data of an earlier run: the cache, reference, backups, staging and restored copy it writes are deleted with <c>--clean</c>, and refused without it.
        /// Earlier runs' results are kept.
        /// </summary>
        /// <exception cref="InvalidDataException">A data folder holds files and <c>--clean</c> is not given</exception>
        private static void PrepareDataFolders(BenchmarkSettings settings, bool clean)
        {
            string[] used = new[] { settings.CacheRoot, settings.ReferenceRoot, settings.BackupFolder, settings.StagingFolder, settings.RestoredRoot }
                .Where(folder => Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
                .ToArray();
            if(used.Length == 0)
            {
                return;
            }

            if(!clean)
            {
                throw new InvalidDataException(Invariant($"{string.Join(", ", used)} hold an earlier run's data: pass --clean to delete them (results are kept), or use another WorkFolder."));
            }

            foreach(string folder in used)
            {
                Console.WriteLine(Invariant($"Deleting {folder}, an earlier run's data"));
                Directory.Delete(folder, recursive: true);
            }
        }

        private static async Task RunStepAsync(string step, BenchmarkSettings settings, SyntheticMarket market, CancellationToken cancellationToken)
        {
            switch(step)
            {
                case "seed":
                    RequireMode(settings, step, real: false);
                    await SeedStep.RunAsync(settings, market, cancellationToken).ConfigureAwait(false);
                    break;
                case "import":
                    RequireMode(settings, step, real: true);
                    await ImportStep.RunAsync(settings, cancellationToken).ConfigureAwait(false);
                    break;
                case "query":
                    bool archived = Directory.Exists(settings.CacheRoot) && ArchiveFileName.ListArchiveFiles(settings.CacheRoot, SearchOption.AllDirectories).Length > 0;
                    await QueryStep.RunAsync(settings, market, ListReference(settings), settings.CacheRoot, archived ? "archive" : "dayfiles", cancellationToken).ConfigureAwait(false);
                    break;
                case "compact":
                    await MaintenanceSteps.CompactAsync(settings, "compact", CompactionMode.Auto, cancellationToken).ConfigureAwait(false);
                    break;
                case "rebuild":
                    await MaintenanceSteps.CompactAsync(settings, "rebuild", CompactionMode.Rebuild, cancellationToken).ConfigureAwait(false);
                    break;
                case "backup":
                    await MaintenanceSteps.BackUpAsync(settings, cancellationToken).ConfigureAwait(false);
                    break;
                case "restore":
                    await MaintenanceSteps.RestoreAsync(settings, cancellationToken).ConfigureAwait(false);
                    break;
                case "verify":
                    await QueryStep.RunAsync(settings, market, ListReference(settings), settings.RestoredRoot, "restored", cancellationToken).ConfigureAwait(false);
                    break;
                case "unpack":
                    await MaintenanceSteps.UnpackAsync(settings, cancellationToken).ConfigureAwait(false);
                    break;
                case "unpacked":
                    await QueryStep.RunAsync(settings, market, ListReference(settings), settings.RestoredRoot, "unpacked", cancellationToken).ConfigureAwait(false);
                    break;
                case "export":
                    DateTime firstDay = settings.IsRealCache ? ListReference(settings).Groups.Min(group => group.Days[0]) : settings.StartDate;
                    await MaintenanceSteps.ExportAsync(settings, new DateOnly(firstDay.Year, firstDay.Month, 1), cancellationToken).ConfigureAwait(false);
                    break;
                case "transport":
                    RequireMode(settings, step, real: true);
                    await TransportStep.RunAsync(settings, ListReference(settings), cancellationToken).ConfigureAwait(false);
                    break;
                case "report":
                    string report = ReportWriter.Write(settings, market, StepResult.ReadAll(settings.ResultsFolder));
                    string path = Path.Combine(settings.ResultsFolder, "report.md");
                    File.WriteAllText(path, report);
                    Console.WriteLine(report);
                    Console.WriteLine(Invariant($"Written to {path}"));
                    break;
                default:
                    throw new ArgumentException(Usage);
            }
        }

        /// <summary>
        /// Refuses a step of the other kind of run: <c>seed</c> on a real cache, <c>import</c> on generated data
        /// </summary>
        /// <exception cref="InvalidDataException">The step does not belong to this kind of run</exception>
        private static void RequireMode(BenchmarkSettings settings, string step, bool real)
        {
            if(settings.IsRealCache != real)
            {
                throw new InvalidDataException(real
                    ? Invariant($"{step} imports SourceCache, which these settings do not name: generated data starts with seed.")
                    : Invariant($"{step} generates data, and these settings name SourceCache: a run on it starts with import."));
            }
        }

        /// <summary>
        /// Lists the imported reference of a run on a real cache, which its queries pick from; <c>null</c> on generated data
        /// </summary>
        private static RealCache ListReference(BenchmarkSettings settings)
        {
            return settings.IsRealCache ? RealCache.List(settings.ReferenceRoot) : null;
        }
    }
}
