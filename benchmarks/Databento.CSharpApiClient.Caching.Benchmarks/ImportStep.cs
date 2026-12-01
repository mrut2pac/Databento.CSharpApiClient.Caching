using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Cache;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// Starts a run on a real cache in place of the seed: copies the source cache into the reference folder, unpacks any archive in that copy
    /// into day files, and copies the reference into the cache the other steps compact, back up and restore. The source is only read; the
    /// reference stays as imported, the day files every query is checked against.
    /// </summary>
    internal static class ImportStep
    {
        public static async Task RunAsync(BenchmarkSettings settings, CancellationToken cancellationToken)
        {
            Console.WriteLine(Invariant($"Importing {settings.SourceCache} into {settings.ReferenceRoot} and {settings.CacheRoot}"));
            using ResourceSampler sampler = new();
            using ProgressWatch<ArchiveUnpackProgress> progress = new(seen => ProgressLine.Report("import", seen.PercentDone, seen.EstimatedRemaining,
                Invariant($"unpacking the copy, group-month {seen.GroupNumber:N0} of {seen.PlannedGroups:N0}, {seen.BytesDone / 1e9:N2} of {seen.PlannedBytes / 1e9:N2} GB"), sampler));
            ImportResult import = await ImportAsync(settings.SourceCache, settings.ReferenceRoot, settings.CacheRoot, settings.MaxParallelGroups, progress, cancellationToken).ConfigureAwait(false);

            ResourceUse use = sampler.Stop();
            StepResult result = new() { Name = "import", Resources = use };
            result.Values["SourceFiles"] = import.SourceFiles;
            result.Values["SourceBytes"] = import.SourceBytes;
            result.Values["ArchiveFilesUnpacked"] = import.ArchiveFilesUnpacked;
            result.Values["DayFiles"] = import.DayFiles;
            result.Values["DayFileBytes"] = import.DayFileBytes;
            result.Values["DayFilesPerSecond"] = import.DayFiles / Math.Max(0.001, use.ElapsedSeconds);
            result.Save(settings.ResultsFolder);
            Console.WriteLine(Invariant($"Import done: {import.SourceFiles:N0} files, {import.SourceBytes / 1e9:N2} GB copied, {import.ArchiveFilesUnpacked:N0} archive files unpacked, {import.DayFiles:N0} day files, {import.DayFileBytes / 1e9:N2} GB, in {use.ElapsedSeconds:N0} s"));
        }

        /// <summary>
        /// Imports a source cache: copies it into the reference folder, leaving its locks out, unpacks the copy's archive files into day files,
        /// and copies the reference into the cache folder
        /// </summary>
        /// <param name="source">The cache to measure on, only read</param>
        /// <param name="reference">The folder of the day files reads are checked against; must be empty or missing</param>
        /// <param name="cache">The cache the steps measure; must be empty or missing</param>
        /// <param name="maxParallelGroups">The unpacker's <see cref="ArchiveUnpackerOptions.MaxParallelGroups"/>, and the files copied at once</param>
        /// <param name="unpackProgress">The unpacker's progress, or <c>null</c></param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <exception cref="InvalidDataException">The source is no cache, is being restored, has a compaction, backup or unpack running, or holds
        /// nothing the cached client serves; or a target folder holds files</exception>
        public static async Task<ImportResult> ImportAsync(string source, string reference, string cache, int maxParallelGroups, IProgress<ArchiveUnpackProgress> unpackProgress, CancellationToken cancellationToken)
        {
            if(!File.Exists(Path.Combine(source, CacheMetadata.FileName)))
            {
                throw new InvalidDataException(Invariant($"{source} is no cache: it has no {CacheMetadata.FileName}."));
            }

            if(File.Exists(Path.Combine(source, CacheRestoreMarker.FileName)))
            {
                throw new InvalidDataException(Invariant($"{source} is being restored: import it once the restore is done."));
            }

            // a compaction, a backup or an unpack holds it while it runs, and moves or deletes files a copy would be reading
            if(File.Exists(Path.Combine(source, CacheRootLock.FileName)))
            {
                throw new InvalidDataException(Invariant($"{source} has a compaction, backup or unpack running: import it once that is done."));
            }

            foreach(string target in new[] { reference, cache })
            {
                if(Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
                {
                    throw new InvalidDataException(Invariant($"{target} is not empty: an import starts on an empty work folder."));
                }
            }

            (long sourceFiles, long sourceBytes) = await CopyAsync(source, reference, maxParallelGroups, cancellationToken).ConfigureAwait(false);

            // the copy is the benchmark's own, so a version 1 cache is marked as its owner would mark it, for the steps to read it
            CacheMetadata.Read(reference, mark: true);
            int archiveFiles = ArchiveFileName.ListArchiveFiles(reference, SearchOption.AllDirectories).Length;
            if(archiveFiles > 0)
            {
                DatabentoArchiveUnpacker unpacker = new(new ArchiveUnpackerOptions
                {
                    CacheRoot = reference,
                    MaxParallelGroups = maxParallelGroups,
                    Progress = unpackProgress,
                });
                ArchiveUnpackReport report = await unpacker.UnpackAsync(cancellationToken).ConfigureAwait(false);
                if(report.FailedGroups.Count > 0)
                {
                    throw new InvalidDataException(Invariant($"{report.FailedGroups.Count} groups of the copy failed to unpack; the first: {report.FailedGroups[0].Group}: {report.FailedGroups[0].Exception.Message}"));
                }
            }

            int dayFiles = RealCache.List(reference).SymbolDayCount;
            if(dayFiles == 0)
            {
                throw new InvalidDataException(Invariant($"{source} holds no symbol-day of a schema the cached client serves: there is nothing to measure."));
            }

            (_, long dayFileBytes) = await CopyAsync(reference, cache, maxParallelGroups, cancellationToken).ConfigureAwait(false);
            return new ImportResult
            {
                SourceFiles = sourceFiles,
                SourceBytes = sourceBytes,
                ArchiveFilesUnpacked = archiveFiles,
                DayFiles = dayFiles,
                DayFileBytes = dayFileBytes,
            };
        }

        /// <summary>
        /// Copies every file of a cache root into another, in the same folders, except the locks of the process that has it open
        /// </summary>
        /// <returns>The files copied and their bytes</returns>
        private static async Task<(long Files, long Bytes)> CopyAsync(string from, string to, int parallelism, CancellationToken cancellationToken)
        {
            string[] files = Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories)
                .Where(path => !(CacheRootLock.IsLockFile(path) && Path.GetDirectoryName(Path.GetRelativePath(from, path)).Length == 0))
                .ToArray();
            long bytes = 0;
            ParallelOptions options = new() { MaxDegreeOfParallelism = parallelism, CancellationToken = cancellationToken };
            await Parallel.ForEachAsync(files, options, (path, _) =>
            {
                string target = Path.Combine(to, Path.GetRelativePath(from, path));
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                File.Copy(path, target);
                Interlocked.Add(ref bytes, new FileInfo(target).Length);
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);

            return (files.Length, bytes);
        }
    }
}
