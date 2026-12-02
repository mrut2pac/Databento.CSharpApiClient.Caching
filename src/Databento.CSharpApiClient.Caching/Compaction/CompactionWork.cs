using System;
using System.IO;
using System.Linq;

using Databento.CSharpApiClient.Caching.Archive;

namespace Databento.CSharpApiClient.Caching.Compaction
{
    /// <summary>
    /// What a group's compaction does with its current version, decided the same way when the run is planned and when the group is
    /// compacted, so the progress weighs each group by the bytes it reads
    /// </summary>
    internal static class CompactionWork
    {
        /// <summary>
        /// Gets whether the run rewrites a version whatever its day files: to convert it to the run's archive format, or in
        /// <see cref="CompactionMode.Rebuild"/>
        /// </summary>
        public static bool Rewrites(ArchiveVersion version, CompactionRun run)
        {
            return version != null && (version.Format != run.ArchiveFormat || run.Options.CompactionMode == CompactionMode.Rebuild);
        }

        /// <summary>
        /// Decides between a rebuild and the next delta generation: always a rebuild for a DbnPack file, which has no delta, and for a
        /// version the run rewrites (<see cref="Rewrites"/>); else by the compaction mode, <see cref="CompactionMode.Auto"/> rebuilding once
        /// the next generation would reach <see cref="ArchiveCompactorOptions.MaxDeltaGeneration"/> or the delta outgrew its share of the
        /// full file
        /// </summary>
        /// <returns><c>false</c> when there is no full file, so the run writes one of the day files</returns>
        public static bool ChoosesRebuild(ArchiveVersion version, CompactionRun run)
        {
            ArchiveCompactorOptions options = run.Options;
            if(version != null && (Rewrites(version, run) || run.ArchiveFormat == ArchiveFormat.DbnPack))
            {
                return true;
            }

            if(version == null || options.CompactionMode == CompactionMode.Delta)
            {
                return false;
            }

            if(options.CompactionMode == CompactionMode.Full || version.DeltaGeneration + 1 >= options.MaxDeltaGeneration)
            {
                return true;
            }

            if(version.DeltaPath == null)
            {
                return false;
            }

            long deltaLength = new FileInfo(version.DeltaPath).Length;
            long fullLength = new FileInfo(version.FullFilePath).Length;
            return deltaLength * 100 > fullLength * options.MaxDeltaSizePercent;
        }

        /// <summary>
        /// Gets whether the run folds a delta into a new full file even with no day file to add, which only <see cref="CompactionMode.Full"/>
        /// does (<see cref="CompactionMode.Rebuild"/> rewrites every version anyway); <see cref="CompactionMode.Auto"/> rebuilds only to
        /// take new day files
        /// </summary>
        public static bool FoldsDelta(ArchiveVersion version, bool writesRebuild, CompactionRun run)
        {
            return writesRebuild && run.Options.CompactionMode == CompactionMode.Full && version?.DeltaPath != null;
        }

        /// <summary>
        /// Gets the bytes a group's compaction reads: its day files, and, when it writes a file over a version, the version's files it
        /// takes in, the full file and its delta for a rebuild, the previous delta for the next delta generation. A group with nothing to
        /// write, only cleaned, reads nothing. A file gone since it was listed counts for nothing, as the group then fails
        /// </summary>
        public static long EstimateBytes(ArchiveGroupRequest request, CompactionRun run)
        {
            long dayFileBytes = request.DayFiles.Sum(dayFile => dayFile.Length);
            try
            {
                string prefix = ArchiveFileName.GetSearchPrefix(request.Dataset, request.Schema, request.Group, request.Year, request.Month, run.Cutoff);
                ArchiveVersion version = ArchiveFileName.FindCurrentVersion(request.ArchiveFiles, prefix);
                if(version == null)
                {
                    return dayFileBytes;
                }

                bool writesRebuild = ChoosesRebuild(version, run);
                if(request.DayFiles.Count == 0 && !Rewrites(version, run) && !FoldsDelta(version, writesRebuild, run))
                {
                    return 0;
                }

                return dayFileBytes + (writesRebuild ? GetFileLengthOrZero(version.FullFilePath) : 0) + GetFileLengthOrZero(version.DeltaPath);
            }
            catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException)
            {
                return dayFileBytes;
            }
        }

        private static long GetFileLengthOrZero(string path)
        {
            return path == null ? 0 : new FileInfo(path).Length;
        }
    }
}
