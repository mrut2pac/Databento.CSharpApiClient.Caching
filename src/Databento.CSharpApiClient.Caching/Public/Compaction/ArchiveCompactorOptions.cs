using System;
using System.Collections.Generic;
using System.ComponentModel;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// Settings of a <see cref="DatabentoArchiveCompactor"/> run
    /// </summary>
    public sealed class ArchiveCompactorOptions
    {
        private ILogger logger = NullLogger.Instance;

        /// <summary>
        /// Gets or sets the cache root, which holds <c>metadata.json</c> and one folder per Databento dataset.
        /// </summary>
        public string CacheRoot { get; set; }

        /// <summary>
        /// Gets or sets what a run writes for a group-month that has a full file: a rebuild, the next delta generation, or either by the two thresholds below;
        /// <see cref="CompactionMode.Rebuild"/> also rewrites a group-month with nothing new, with the run's settings.
        /// </summary>
        public CompactionMode CompactionMode { get; set; } = CompactionMode.Auto;

        /// <summary>
        /// Gets or sets the format the archive files are written in; <c>null</c>, the default, keeps the format the cache's <c>metadata.json</c> records, Parquet for a cache that records none.
        /// A run that is no dry run, set to another format than the one recorded, records it there as it starts, so later runs keep it, and converts each group as it reaches it;
        /// the client reads either format meanwhile. A cache that records a format is format version 3, which versions before 1.8 do not open, or 4 once set to DbnPack,
        /// which versions before 1.10 do not open. <see cref="CompactionMode"/>, <see cref="MaxDeltaGeneration"/> and <see cref="MaxDeltaSizePercent"/> apply to Parquet only:
        /// a DbnPack file is rebuilt whole by each run that changes it, the days it keeps copied as their blocks, and by every <see cref="CompactionMode.Rebuild"/> run, which encodes every day again.
        /// </summary>
        public ArchiveFormat? ArchiveFormat { get; set; }

        /// <summary>
        /// Gets or sets the order a <see cref="Caching.ArchiveFormat.DbnPack"/> file holds its symbol-days in, by symbol then day by default; a file keeps its order until a run rebuilds it.
        /// </summary>
        public DbnBlockOrder DbnBlockOrder { get; set; } = DbnBlockOrder.BySymbolThenDay;

        /// <summary>
        /// Gets or sets the zstd level a <see cref="Caching.ArchiveFormat.DbnPack"/> file's blocks are written at, from 1 to 19; 3 by default, the level day files are written at.
        /// A higher level makes a smaller file for more compaction time: on real days, 1-second data came to 60.6 % of its <c>.dbn.zst</c> day files at 3, 58.0 % at 9 and 53.6 % at 19,
        /// at about 1.5 to 4 and 20 to 30 times the encoding time. Reads take the same time at any level. A day a run keeps is copied as its blocks, at the level it was written at;
        /// a <see cref="CompactionMode.Rebuild"/> run encodes every day again, at this level.
        /// </summary>
        public int DbnBlockCompressionLevel { get; set; } = 3;

        /// <summary>
        /// Gets or sets which encoding a <see cref="Caching.ArchiveFormat.DbnPack"/> file's slice blocks are written in, for every schema not in <see cref="DbnBlockEncodingBySchema"/>;
        /// <c>null</c>, the default, gives each schema its own: <see cref="DbnBlockEncodingChoice.ZstdOnly"/> for <c>statistics</c>, whose symbol-days mostly hold a record or a few,
        /// <see cref="DbnBlockEncodingChoice.WordTransformShuffleZstd"/> for the rest. A day a run keeps is copied as its blocks, in the encoding it was written in;
        /// a <see cref="CompactionMode.Rebuild"/> run encodes every day again.
        /// </summary>
        public DbnBlockEncodingChoice? DbnBlockEncoding { get; set; }

        /// <summary>
        /// Gets or sets the encoding of a schema's slice blocks, by Databento's name of the schema, such as <c>statistics</c>, winning over <see cref="DbnBlockEncoding"/>; empty by default.
        /// Names are matched as Databento writes them, in lower case; a name of no schema the cache holds is refused, as is <c>null</c>.
        /// </summary>
        public IReadOnlyDictionary<string, DbnBlockEncodingChoice> DbnBlockEncodingBySchema { get; set; } = new Dictionary<string, DbnBlockEncodingChoice>();

        /// <summary>
        /// Gets or sets the delta generation <see cref="CompactionMode.Auto"/> never writes, rebuilding the full file instead; 1 or more.
        /// </summary>
        public int MaxDeltaGeneration { get; set; } = 9;

        /// <summary>
        /// Gets or sets the size, in percent of its full file's, past which <see cref="CompactionMode.Auto"/> folds a delta into a rebuild; 0 or more.
        /// </summary>
        public int MaxDeltaSizePercent { get; set; } = 25;

        /// <summary>
        /// Gets or sets how many days old a day must be before its day file is archived, by the UTC date; 0, the default, archives every day file, which the cache saves only for final days.
        /// </summary>
        public int MinDayAgeDays { get; set; }

        /// <summary>
        /// Gets or sets what happens to empty days: archived as empty and final, or dropped so they are asked for again.
        /// </summary>
        public EmptyDayArchiving EmptyDayArchiving { get; set; } = EmptyDayArchiving.Archive;

        /// <summary>
        /// Gets or sets the same as <see cref="EmptyDayArchiving"/>, its name before 1.10.0.
        /// </summary>
        [Obsolete("Use EmptyDayArchiving. EmptyDays is removed in 2.0.0.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public EmptyDayArchiving EmptyDays { get => this.EmptyDayArchiving; set => this.EmptyDayArchiving = value; }

        /// <summary>
        /// Gets or sets how a written file is checked against its sources before it is published; <see cref="ArchiveVerification.RecordsOrBlocks"/> by default.
        /// </summary>
        public ArchiveVerification Verification { get; set; } = ArchiveVerification.RecordsOrBlocks;

        /// <summary>
        /// Gets or sets the checks run on the day-file days of each group-month before its file is published; empty by default. A day a check finds suspect is reported and archived all the same.
        /// </summary>
        public IReadOnlyList<IArchiveDayCheck> DayChecks { get; set; } = Array.Empty<IArchiveDayCheck>();

        /// <summary>
        /// Gets or sets whether the run only writes and verifies its new files into <see cref="DryRunFolder"/> and changes nothing in the cache.
        /// </summary>
        public bool DryRun { get; set; }

        /// <summary>
        /// Gets or sets whether a day folder the run empties of its day files is deleted; default <c>true</c>. A folder that holds anything, such as a day file a client saved during the run, is kept;
        /// a client finding its day folder gone creates it again.
        /// </summary>
        public bool DeleteEmptyDayDirectories { get; set; } = true;

        /// <summary>
        /// Gets or sets the folder a dry run writes into, in the cache's layout; it neither holds nor is inside the cache root.
        /// </summary>
        public string DryRunFolder { get; set; }

        /// <summary>
        /// Gets or sets how many times a file is tried to be deleted before it is left for the next run; 1 or more.
        /// </summary>
        public int RetireAttempts { get; set; } = 5;

        /// <summary>
        /// Gets or sets the wait after the first failed delete; each further failure doubles it, up to a minute.
        /// </summary>
        public TimeSpan RetireRetryDelay { get; set; } = TimeSpan.FromSeconds(2);

        /// <summary>
        /// Gets or sets how many groups are compacted at once; 1, the default, compacts them one after another. Groups write separate files,
        /// so a run gets faster with more until the disks are the limit.
        /// </summary>
        public int MaxParallelGroups { get; set; } = 1;

        /// <summary>
        /// Gets or sets the clock of build times, day ages and retry waits.
        /// </summary>
        internal TimeProvider Clock { get; set; } = TimeProvider.System;

        /// <summary>
        /// Gets or sets the same clock, the package's own tests' to set; leave it unset. Removed from the public API in 2.0.0.
        /// </summary>
        [Obsolete("TimeProvider is for this package's own tests; leave it unset. It is removed from the public API in 2.0.0.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public TimeProvider TimeProvider { get => this.Clock; set => this.Clock = value; }

        /// <summary>
        /// Gets or sets what is told the run's progress as each group starts; <c>null</c> for nothing. With <see cref="MaxParallelGroups"/> above 1 it may be called from several threads at once,
        /// and out of group order. An exception it throws is ignored, since progress is only diagnostic.
        /// </summary>
        public IProgress<ArchiveCompactionProgress> Progress { get; set; }

        /// <summary>
        /// Gets or sets the logger the run is written to: its start and end, each group's files, retried deletes, unreadable day files, suspect days and failed groups.
        /// Default, and when set to <c>null</c>, <see cref="NullLogger.Instance"/>: nothing is logged. Its methods shall not throw;
        /// anything they throw is dropped, losing the line but never changing what is served or written. It may be called from several threads at once, so it must be thread-safe.
        /// </summary>
        public ILogger Logger
        {
            get => this.logger;
            set => this.logger = value ?? NullLogger.Instance;
        }
    }
}
