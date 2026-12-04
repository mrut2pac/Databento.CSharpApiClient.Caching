using System;
using System.Collections.Generic;
using System.Diagnostics;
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
            // one watch for the copies and the unpack, so it prints whichever is running, never the last report of one that is done
            using ProgressWatch<object> progress = new(seen =>
            {
                if(seen is ImportCopyProgress copy)
                {
                    ProgressLine.Report("import", copy.PercentDone, copy.EstimatedRemaining,
                        Invariant($"copying {copy.Copy}, {copy.FilesDone:N0} of {copy.Files:N0} files, {copy.BytesDone / 1e9:N2} of {copy.Bytes / 1e9:N2} GB"), sampler);
                }
                else if(seen is ArchiveUnpackProgress unpack)
                {
                    ProgressLine.Report("import", unpack.PercentDone, unpack.EstimatedRemaining,
                        Invariant($"unpacking the copy, group-month {unpack.GroupNumber:N0} of {unpack.PlannedGroups:N0}, {unpack.BytesDone / 1e9:N2} of {unpack.PlannedBytes / 1e9:N2} GB"), sampler);
                }
            });
            ImportResult import = await ImportAsync(
                settings.SourceCache,
                settings.ReferenceRoot,
                settings.CacheRoot,
                settings.MaxParallelGroups,
                progress,
                progress,
                cancellationToken).ConfigureAwait(false);

            ResourceUse use = sampler.Stop();
            StepResult result = new() { Name = "import", Resources = use, Imported = import.Schemas.ToList() };
            result.Values["SourceFiles"] = import.SourceFiles;
            result.Values["SourceBytes"] = import.SourceBytes;
            result.Values["ArchiveFilesUnpacked"] = import.ArchiveFilesUnpacked;
            result.Values["DayFiles"] = import.DayFiles;
            result.Values["DayFileBytes"] = import.DayFileBytes;
            result.Values["Days"] = import.Days;
            result.Values["DayFilesPerSecond"] = import.DayFiles / Math.Max(0.001, use.ElapsedSeconds);
            result.Save(settings.ResultsFolder);
            Console.WriteLine(Invariant($"Import done: {import.SourceFiles:N0} files, {import.SourceBytes / 1e9:N2} GB copied, {import.ArchiveFilesUnpacked:N0} archive files unpacked,")
                + Invariant($" {import.DayFiles:N0} day files, {import.DayFileBytes / 1e9:N2} GB, in {use.ElapsedSeconds:N0} s"));
        }

        /// <summary>
        /// Imports a source cache: copies it into the reference folder, leaving its locks out, unpacks the copy's archive files into day files,
        /// and copies the reference into the cache folder
        /// </summary>
        /// <param name="source">The cache to measure on, only read</param>
        /// <param name="reference">The folder of the day files reads are checked against; must be empty or missing</param>
        /// <param name="cache">The cache the steps measure; must be empty or missing</param>
        /// <param name="maxParallelGroups">The unpacker's <see cref="ArchiveUnpackerOptions.MaxParallelGroups"/>, and the files copied at once</param>
        /// <param name="copyProgress">The copies' progress, told after each file, or <c>null</c></param>
        /// <param name="unpackProgress">The unpacker's progress, or <c>null</c></param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <exception cref="InvalidDataException">The source is no cache, is being restored, has a compaction, backup or unpack running, or holds
        /// nothing the cached client serves; or a target folder holds files</exception>
        public static async Task<ImportResult> ImportAsync(
            string source,
            string reference,
            string cache,
            int maxParallelGroups,
            IProgress<ImportCopyProgress> copyProgress,
            IProgress<ArchiveUnpackProgress> unpackProgress,
            CancellationToken cancellationToken)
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

            (long sourceFiles, long sourceBytes) = await CopyAsync(source, reference, "the source into the reference", maxParallelGroups, copyProgress, cancellationToken).ConfigureAwait(false);

            // the copy is the benchmark's own, so a version 1 cache is marked as its owner would mark it, for the steps to read it
            CacheMetadata.Read(reference, markLegacyAsCurrent: true);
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
                    throw new InvalidDataException(Invariant($"{report.FailedGroups.Count} groups of the copy failed to unpack; the ")
                        + Invariant($"first: {report.FailedGroups[0].GroupDisplayName}: {report.FailedGroups[0].Exception.Message}"));
                }
            }

            RealCache listed = RealCache.List(reference);
            int dayFiles = listed.SymbolDayCount;
            if(dayFiles == 0)
            {
                throw new InvalidDataException(Invariant($"{source} holds no symbol-day of a schema the cached client serves: there is nothing to measure."));
            }

            (_, long dayFileBytes) = await CopyAsync(reference, cache, "the reference into the cache", maxParallelGroups, copyProgress, cancellationToken).ConfigureAwait(false);
            return new ImportResult
            {
                SourceFiles = sourceFiles,
                SourceBytes = sourceBytes,
                ArchiveFilesUnpacked = archiveFiles,
                DayFiles = dayFiles,
                DayFileBytes = dayFileBytes,
                Days = listed.Groups.SelectMany(group => group.Days).Distinct().Count(),
                Schemas = Describe(listed),
            };
        }

        /// <summary>
        /// Describes a listed reference by dataset and schema, as an import saves it for the report
        /// </summary>
        public static List<ImportedSchema> Describe(RealCache listed)
        {
            return listed.Groups.Select(group => new ImportedSchema
            {
                Dataset = group.Dataset,
                Schema = group.Schema,
                SymbolDays = group.SymbolDays.Count,
                Days = group.Days.Count,
                FirstDay = group.Days[0],
                LastDay = group.Days[^1],
            }).ToList();
        }

        /// <summary>
        /// Copies every file of a cache root into another, in the same folders, except the locks of the process that has it open
        /// </summary>
        /// <returns>The files copied and their bytes</returns>
        private static async Task<(long Files, long Bytes)> CopyAsync(string from, string to, string copy, int parallelism, IProgress<ImportCopyProgress> progress, CancellationToken cancellationToken)
        {
            FileInfo[] files = new DirectoryInfo(from).EnumerateFiles("*", SearchOption.AllDirectories)
                .Where(file => !(CacheRootLock.IsLockFile(file.FullName) && Path.GetDirectoryName(Path.GetRelativePath(from, file.FullName)).Length == 0))
                .ToArray();
            long planned = files.Sum(file => file.Length);
            long filesDone = 0;
            long bytes = 0;
            Stopwatch clock = Stopwatch.StartNew();
            ParallelOptions options = new() { MaxDegreeOfParallelism = parallelism, CancellationToken = cancellationToken };
            await Parallel.ForEachAsync(files, options, (file, _) =>
            {
                string target = Path.Combine(to, Path.GetRelativePath(from, file.FullName));
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                File.Copy(file.FullName, target);
                long done = Interlocked.Add(ref bytes, new FileInfo(target).Length);
                progress?.Report(new ImportCopyProgress
                {
                    Copy = copy,
                    FilesDone = Interlocked.Increment(ref filesDone),
                    Files = files.Length,
                    BytesDone = done,
                    Bytes = Math.Max(planned, done),
                    Elapsed = clock.Elapsed,
                });
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);

            return (files.Length, bytes);
        }
    }
}
