using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// Settings of a <see cref="CachedDatabentoClient"/>
    /// </summary>
    public sealed class CachedDatabentoClientOptions
    {
        /// <summary>
        /// Databento's own limit on the symbols of one request
        /// </summary>
        public const int MaxSymbolsDatabentoTakes = 2000;

        /// <summary>
        /// The default <see cref="SettleDelay"/>
        /// </summary>
        internal static readonly TimeSpan DefaultSettleDelay = TimeSpan.FromMinutes(15);

        /// <summary>
        /// The longest <see cref="SettleDelay"/> taken
        /// </summary>
        internal static readonly TimeSpan MaxSettleDelay = TimeSpan.FromDays(1);

        /// <summary>
        /// The default <see cref="AvailableEndRefreshInterval"/>
        /// </summary>
        internal static readonly TimeSpan DefaultAvailableEndRefreshInterval = TimeSpan.FromMinutes(15);

        /// <summary>
        /// The default <see cref="ArchiveIndexMemoryBudget"/>, 2 GiB, which keeps the indexes of every month of the full benchmark archive
        /// </summary>
        internal const long DefaultArchiveIndexMemoryBudget = 2L << 30;

        /// <summary>
        /// The default <see cref="MaxOpenArchiveFiles"/>, 512: half the open files a process may have by default on Linux, 1,024
        /// </summary>
        internal const int DefaultMaxOpenArchiveFiles = 512;

        /// <summary>
        /// The default <see cref="OpenParquetFileMemoryBudget"/>, 2 GiB, what the open Parquet files were bounded by before 1.10, under <see cref="ArchiveMemoryBudget"/>
        /// </summary>
        internal const long DefaultOpenParquetFileMemoryBudget = 2L << 30;

        /// <summary>
        /// The default <see cref="MaxSliceDecodesPerRead"/>: 4, or the processor count when there are fewer
        /// </summary>
        internal static readonly int DefaultMaxSliceDecodesPerRead = Math.Min(4, Environment.ProcessorCount);

        private ILogger logger = NullLogger.Instance;

        /// <summary>
        /// Gets or sets the settings of the Databento clients the downloads go through: API key, base URI, timeout and retries.
        /// Required, with an API key, for the owner and a <see cref="CacheRole.Reader"/>, which uses them only for Databento's metadata and symbology calls;
        /// ignored by <see cref="CacheRole.Offline"/>.
        /// </summary>
        public DatabentoOptions Databento { get; set; }

        /// <summary>
        /// Gets or sets the cache's root folder, created when its owner opens it. Required.
        /// </summary>
        public string CacheRoot { get; set; }

        /// <summary>
        /// Gets or sets what the client may do to the cache: download and save into it as its one owner, read it beside the owner, or read it with no connection to Databento.
        /// Default <see cref="CacheRole.Owner"/>.
        /// </summary>
        public CacheRole Role { get; set; } = CacheRole.Owner;

        /// <summary>
        /// Gets or sets how records are downloaded. Default <see cref="DatabentoTransport.Dbn"/>, the records day files hold.
        /// </summary>
        public DatabentoTransport Transport { get; set; } = DatabentoTransport.Dbn;

        /// <summary>
        /// Gets or sets when a final day answered with no records is saved as empty. Default <see cref="EmptyDayPolicy.CacheWhenNotListed"/>.
        /// </summary>
        public EmptyDayPolicy EmptyDayPolicy { get; set; } = EmptyDayPolicy.CacheWhenNotListed;

        /// <summary>
        /// Gets or sets the same as <see cref="EmptyDayPolicy"/>, its name before 1.10.0.
        /// </summary>
        [Obsolete("Use EmptyDayPolicy. EmptyDays is removed in 2.0.0.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public EmptyDayPolicy EmptyDays { get => this.EmptyDayPolicy; set => this.EmptyDayPolicy = value; }

        /// <summary>
        /// Gets or sets what a <see cref="CacheMode.Bypass"/> request does with a cached day answered with no records.
        /// Default <see cref="Caching.BypassMissAction.KeepCached"/>.
        /// </summary>
        public BypassMissAction BypassMissAction { get; set; } = BypassMissAction.KeepCached;

        /// <summary>
        /// Gets or sets the most symbols one download request carries, 1 to 2,000. Default 2,000, Databento's limit.
        /// </summary>
        public int MaxSymbolsPerRequest { get; set; } = MaxSymbolsDatabentoTakes;

        /// <summary>
        /// Gets or sets how long after its UTC day ends a downloaded day is first saved; a newer day is served and not saved.
        /// Databento may still be finalizing a day just after midnight, so a license that serves it then could otherwise lock in incomplete data.
        /// Zero to 24 hours, inclusive; default 15 minutes.
        /// </summary>
        public TimeSpan SettleDelay { get; set; } = DefaultSettleDelay;

        /// <summary>
        /// Gets or sets whether each time-series download first reads Databento's dataset range and the conditions of the days not yet known final.
        /// When <c>true</c>, days past the available end are served empty and not saved, and only days whose condition is <c>available</c>, or with no condition listed, are saved.
        /// Default <c>false</c>: the download goes straight to Databento with no metadata call before it.
        /// </summary>
        public bool CheckAvailabilityFirst { get; set; }

        /// <summary>
        /// Gets or sets how long an available end read after Databento refused a download as past it is used:
        /// until the next multiple of the interval on the UTC clock (read at 00:20 with 15 minutes, until 00:30), requests are cut at it before they are sent; after it the next request goes uncut.
        /// Used only when <see cref="CheckAvailabilityFirst"/> is <c>false</c>; above zero and dividing a day evenly; default 15 minutes.
        /// </summary>
        public TimeSpan AvailableEndRefreshInterval { get; set; } = DefaultAvailableEndRefreshInterval;

        /// <summary>
        /// Gets or sets what a time-series call does with the days past the available end it cut a request at: served empty and not saved,
        /// or the refusal thrown once the other days are served and saved.
        /// Used only when <see cref="CheckAvailabilityFirst"/> is <c>false</c>; every other refusal throws either way.
        /// Default <see cref="Caching.AvailableEndRefusal.ServeEmpty"/>.
        /// </summary>
        public AvailableEndRefusal AvailableEndRefusal { get; set; } = AvailableEndRefusal.ServeEmpty;

        /// <summary>
        /// Gets or sets how often a batch job's state is asked for while
        /// <see cref="CachedDatabentoClient.RunBatchJobAsync(string, string, IReadOnlyList{string}, DateTimeOffset, DateTimeOffset, decimal, CancellationToken)"/> waits for it.
        /// Default 30 seconds.
        /// </summary>
        public TimeSpan BatchPollInterval { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>
        /// Gets or sets the folder a batch job's files are downloaded into before they are saved as day files, each job in a folder of its own that is deleted after.
        /// Default <c>null</c>: the system's temporary folder.
        /// A job's files take as much room as it bought.
        /// </summary>
        public string BatchDownloadFolder { get; set; }

        /// <summary>
        /// Gets or sets about how many bytes of heap the indexes of the archive files kept between reads may take: the symbol-days each file holds, and a DbnPack file's map of its blocks.
        /// The group-months read longest ago are dropped beyond it, and their indexes read again when next read; the group-month read last is kept even when it alone takes more.
        /// The budget closes no file: the files are kept open apart, up to <see cref="MaxOpenArchiveFiles"/>, and each is closed once no read used it for one to two minutes;
        /// the Parquet files' own memory comes under <see cref="OpenParquetFileMemoryBudget"/>.
        /// Above zero; default 2 GiB.
        /// </summary>
        public long ArchiveIndexMemoryBudget { get; set; } = DefaultArchiveIndexMemoryBudget;

        /// <summary>
        /// Gets or sets the same as <see cref="ArchiveIndexMemoryBudget"/>, its name before 1.10.0, when it bounded the open files too.
        /// </summary>
        [Obsolete("Use ArchiveIndexMemoryBudget. ArchiveMemoryBudget is removed in 2.0.0.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public long ArchiveMemoryBudget { get => this.ArchiveIndexMemoryBudget; set => this.ArchiveIndexMemoryBudget = value; }

        /// <summary>
        /// Gets or sets the most archive files kept open between reads, of either format: the least recently used are closed beyond it, and opened again when next read.
        /// It keeps a host under the open files a process may have; a file a read is using stays open until the read is done.
        /// 1 or more; default 512.
        /// </summary>
        public int MaxOpenArchiveFiles { get; set; } = DefaultMaxOpenArchiveFiles;

        /// <summary>
        /// Gets or sets about how many bytes of heap the Parquet archive files kept open between reads may take: each one's footer and the row group it last decoded,
        /// about 50 MB for a month of SPXW options.
        /// The files read longest ago are closed beyond it, and opened again when next read; the file read last stays open even when it alone takes more.
        /// A DbnPack file kept open takes none, its indexes coming under <see cref="ArchiveIndexMemoryBudget"/>.
        /// Above zero; default 2 GiB.
        /// </summary>
        public long OpenParquetFileMemoryBudget { get; set; } = DefaultOpenParquetFileMemoryBudget;

        /// <summary>
        /// Gets or sets how many of a symbol-day's slices one read decodes and parses at once, from a DbnPack archive file that keeps the day in time slices,
        /// as it keeps the 1-second schemas in 15-minute slices.
        /// A read of part of a day decodes only the slices it covers.
        /// 1 or more; default 4, or the processor count when there are fewer.
        /// </summary>
        public int MaxSliceDecodesPerRead { get; set; } = DefaultMaxSliceDecodesPerRead;

        /// <summary>
        /// Gets or sets the clock, which decides when an unreadable archive file is tried again,
        /// paces the batch job polls and the short waits before a cache file another process holds is opened again, and times the downloads the logger is told of.
        /// A clock whose timers fire only when a test moves it holds such a wait until it does.
        /// Default <see cref="System.TimeProvider.System"/>.
        /// </summary>
        internal TimeProvider Clock { get; set; } = TimeProvider.System;

        /// <summary>
        /// Gets or sets the same clock, the package's own tests' to set; leave it unset. Removed from the public API in 2.0.0.
        /// </summary>
        [Obsolete("TimeProvider is for this package's own tests; leave it unset. It is removed from the public API in 2.0.0.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public TimeProvider TimeProvider { get => this.Clock; set => this.Clock = value; }

        /// <summary>
        /// Gets or sets the logger the client's decisions are written to: each symbol-day served from its day file or the archive or not cached, each download from Databento,
        /// each save, and refusals and unreadable files.
        /// Default, and when set to <c>null</c>, <see cref="NullLogger.Instance"/>: nothing is logged.
        /// Its methods shall not throw; anything they throw is dropped, losing the line but never changing what is served or written.
        /// It may be called from several threads at once, so it must be thread-safe.
        /// </summary>
        public ILogger Logger
        {
            get => this.logger;
            set => this.logger = value ?? NullLogger.Instance;
        }
    }
}
