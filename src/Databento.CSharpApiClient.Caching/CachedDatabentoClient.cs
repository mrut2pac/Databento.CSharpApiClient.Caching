using System;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.Caching.Client;
using Databento.CSharpApiClient.Caching.Logging;
using Databento.CSharpApiClient.Transport;

using Microsoft.Extensions.Logging;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// The Databento client's time-series calls, served from a disk cache: each UTC day a range touches, per symbol, from its day file, else
    /// from the archive the compactor builds, else downloaded whole and saved as a day file before the call returns, once its UTC day has
    /// ended plus <see cref="CachedDatabentoClientOptions.SettleDelay"/>, so each symbol-day is paid for once. A download goes straight to
    /// Databento with no metadata call before it, and one refused as past the available end is cut at that end and sent once more
    /// (<see cref="CachedDatabentoClientOptions.CheckAvailabilityFirst"/> reads the dataset's range and conditions first instead). The calls
    /// take the client's arguments plus a <see cref="CacheMode"/> and return the record interfaces in time order, trimmed to the range;
    /// Databento's metadata and symbology calls are passed through uncached, so one client serves all of them.
    /// </summary>
    /// <remarks>
    /// Thread-safe: concurrent calls share the cache, and one download per symbol-day runs at a time. A cache root has one owner, which
    /// downloads into it, and may have readers beside it (<see cref="CachedDatabentoClientOptions.Role"/>).
    /// A record's day is the UTC date of the timestamp Databento filters a range on, <c>ts_recv</c> where the schema has one, else <c>ts_event</c>.
    /// A symbol's download covers its first to its last uncached day, so cached days between them are bought again,
    /// and not saved over: ask for runs of days to avoid it.
    /// <para>
    /// A day the cache does not hold throws <see cref="NotCachedException"/> where it is not downloaded. An <see cref="System.IO.IOException"/>
    /// never means that: the cache could not be read or written just then. A month folder could not be listed, a day file could not be
    /// saved, or a cache file another process holds open without sharing it, such as an antivirus scan, was still held after 750 ms of
    /// tries. The last is temporary, and the same call can be tried again.
    /// </para>
    /// </remarks>
    public sealed partial class CachedDatabentoClient : ICachedDatabentoClient
    {
        /// <summary>
        /// The JSON client the metadata calls and JSON downloads go through, or null for an offline client
        /// </summary>
        private readonly DatabentoJsonClient jsonClient;

        /// <summary>
        /// The DBN client the records are downloaded with, or null when they are downloaded as JSON
        /// </summary>
        private readonly DatabentoClient dbnClient;

        private readonly CachedTimeseries timeseries;

        private readonly BatchJobs batchJobs;

        /// <summary>
        /// The archive files read, kept open between calls
        /// </summary>
        private readonly ArchiveCatalog catalog;

        private readonly ILogger logger;

        private readonly SymbolDayStore store;

        /// <summary>
        /// The lock the owner holds on the cache root while it lives, or null for a reader
        /// </summary>
        private readonly CacheOwnerLock ownerLock;

        private readonly string cacheRoot;

        /// <summary>
        /// Opens a cache
        /// </summary>
        /// <param name="options">Settings; read once, so later changes to them are not seen</param>
        /// <exception cref="ArgumentException">A setting is missing or out of range</exception>
        /// <exception cref="InvalidOperationException">A restore of the cache is in progress; another owner holds the cache root; an
        /// owner cannot write the cache root; or a reader or offline client opens a version 1 cache, which only its owner marks</exception>
        /// <exception cref="System.IO.InvalidDataException">The cache root's <c>metadata.json</c> is not one this build accepts</exception>
        public CachedDatabentoClient(CachedDatabentoClientOptions options)
            : this(options, null)
        {
        }

        /// <summary>
        /// Opens a cache whose downloads go through a given transport, for tests
        /// </summary>
        internal CachedDatabentoClient(CachedDatabentoClientOptions options, IHttpTransport transport)
        {
            CachedDatabentoClientOptions settings = CopyChecked(options);
            bool readOnly = settings.Role != CacheRole.Owner;
            if(!readOnly)
            {
                // taken before the restore marker is looked for, so a restore that writes its marker after this sees the lock, and before the
                // metadata is read, so only the owner ever marks it
                this.ownerLock = CacheOwnerLock.Take(settings.CacheRoot);
            }

            try
            {
                CacheRestoreMarker.ThrowIfPresent(settings.CacheRoot, "The cached client");
                if(readOnly)
                {
                    CacheMetadata.ReadUnmarked(settings.CacheRoot);
                }
                else
                {
                    CacheMetadata.Read(settings.CacheRoot);
                }

                this.cacheRoot = settings.CacheRoot;
                this.logger = settings.Logger;
                if(settings.Role != CacheRole.Offline)
                {
                    this.jsonClient = new DatabentoJsonClient(settings.Databento, transport);
                }

                if(settings.Role == CacheRole.Owner && settings.Transport == DatabentoTransport.Dbn)
                {
                    // a reader's key serves only the metadata and symbology calls; only the owner downloads
                    this.dbnClient = new DatabentoClient(settings.Databento, transport);
                }

                if(settings.Transport != DatabentoTransport.Dbn)
                {
                    // the attribute warns only code that names the value; a host binding its options from configuration learns of it here
                    this.logger.JsonTransportObsolete();
                }

                this.catalog = new ArchiveCatalog(
                    settings.Clock,
                    this.OnArchiveFileUnreadable,
                    settings.Logger,
                    settings.ArchiveIndexMemoryBudget,
                    settings.MaxSliceDecodesPerRead,
                    settings.OpenParquetFileMemoryBudget,
                    settings.MaxOpenArchiveFiles);
                this.store = new SymbolDayStore(settings.CacheRoot, CacheMetadata.UtcCutoff, this.catalog, settings.Logger, keepUnparseable: readOnly, clock: settings.Clock);
                DatasetAvailability availability = new();
                this.timeseries = new CachedTimeseries(settings, this.jsonClient, this.dbnClient, this.store, availability);
                this.batchJobs = new BatchJobs(settings, this.jsonClient, this.store, availability, new BatchIngestion(settings, this.jsonClient, this.store));
            }
            catch
            {
                this.jsonClient?.Dispose();
                this.dbnClient?.Dispose();
                this.catalog?.Dispose();
                this.ownerLock?.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Raised once per archive file per UTC day when an archive file cannot be read, for the host to alarm on. Meanwhile its days are
        /// served as <see cref="ArchiveFileUnreadableEventArgs"/> says, and the file is tried again after 10 minutes. A handler that throws is
        /// ignored.
        /// </summary>
        public event EventHandler<ArchiveFileUnreadableEventArgs> ArchiveFileUnreadable;

        /// <summary>
        /// Gets the DBN client the records are downloaded with, or null when they are downloaded as JSON, for tests
        /// </summary>
        internal DatabentoClient DbnClient => this.dbnClient;

        /// <summary>
        /// Gets how many times a month folder was listed, for tests
        /// </summary>
        internal long MonthFolderListingCount => this.store.MonthFolderListingCount;

        /// <summary>
        /// Releases the Databento clients and their HTTP transport, closes the archive files kept open, and releases the owner's lock of
        /// the cache root
        /// </summary>
        public void Dispose()
        {
            this.jsonClient?.Dispose();
            this.dbnClient?.Dispose();
            this.catalog.Dispose();
            this.ownerLock?.Dispose();
        }

        /// <summary>
        /// Gets the JSON client the metadata and symbology calls are passed through
        /// </summary>
        /// <exception cref="InvalidOperationException">The client is offline</exception>
        private DatabentoJsonClient PassThroughJsonClient => this.jsonClient
            ?? throw new InvalidOperationException(Invariant($"This cached client is in Offline mode: it reads only {this.cacheRoot} and makes no call to Databento, so Databento's metadata and ")
                + Invariant($"symbology calls are not available. Open it as {nameof(CacheRole.Reader)}, with an API key, to make them."));

        private static CachedDatabentoClientOptions CopyChecked(CachedDatabentoClientOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            if(!Enum.IsDefined(options.Role))
            {
                throw new ArgumentException(Invariant($"Role {options.Role} must be one of its values."), nameof(options));
            }

            if(options.Role != CacheRole.Offline && string.IsNullOrWhiteSpace(options.Databento?.ApiKey))
            {
                throw new ArgumentException(
                    Invariant($"Databento settings with an API key are needed for the {options.Role} role. A client that only reads the cache, with no key and no connection, opens ")
                        + Invariant($"as {nameof(CacheRole.Offline)}."),
                    nameof(options));
            }

            if(string.IsNullOrWhiteSpace(options.CacheRoot))
            {
                throw new ArgumentException("A cache root is needed.", nameof(options));
            }

            if(!Enum.IsDefined(options.Transport) || !Enum.IsDefined(options.EmptyDayPolicy) || !Enum.IsDefined(options.BypassMissAction) || !Enum.IsDefined(options.AvailableEndRefusal))
            {
                throw new ArgumentException(
                    Invariant($"Transport {options.Transport}, EmptyDayPolicy {options.EmptyDayPolicy}, BypassMissAction {options.BypassMissAction} and ")
                        + Invariant($"AvailableEndRefusal {options.AvailableEndRefusal} must each be one of their values."),
                    nameof(options));
            }

            if(options.MaxSymbolsPerRequest < 1 || options.MaxSymbolsPerRequest > CachedDatabentoClientOptions.MaxSymbolsDatabentoTakes)
            {
                throw new ArgumentException(Invariant($"MaxSymbolsPerRequest {options.MaxSymbolsPerRequest} must be 1 to {CachedDatabentoClientOptions.MaxSymbolsDatabentoTakes}."), nameof(options));
            }

            if(options.BatchPollInterval <= TimeSpan.Zero)
            {
                throw new ArgumentException(Invariant($"BatchPollInterval {options.BatchPollInterval} must be above zero."), nameof(options));
            }

            if(options.ArchiveIndexMemoryBudget <= 0)
            {
                throw new ArgumentException(Invariant($"ArchiveIndexMemoryBudget {options.ArchiveIndexMemoryBudget} must be above zero."), nameof(options));
            }

            if(options.MaxOpenArchiveFiles < 1)
            {
                throw new ArgumentException(Invariant($"MaxOpenArchiveFiles {options.MaxOpenArchiveFiles} must be 1 or more."), nameof(options));
            }

            if(options.OpenParquetFileMemoryBudget <= 0)
            {
                throw new ArgumentException(Invariant($"OpenParquetFileMemoryBudget {options.OpenParquetFileMemoryBudget} must be above zero."), nameof(options));
            }

            if(options.MaxSliceDecodesPerRead < 1)
            {
                throw new ArgumentException(Invariant($"MaxSliceDecodesPerRead {options.MaxSliceDecodesPerRead} must be 1 or more."), nameof(options));
            }

            if(options.Clock == null)
            {
                throw new ArgumentException("A TimeProvider is needed.", nameof(options));
            }

            if(options.SettleDelay < TimeSpan.Zero || options.SettleDelay > CachedDatabentoClientOptions.MaxSettleDelay)
            {
                throw new ArgumentException(Invariant($"SettleDelay {options.SettleDelay} must be {TimeSpan.Zero} to {CachedDatabentoClientOptions.MaxSettleDelay}, inclusive."), nameof(options));
            }

            if(options.AvailableEndRefreshInterval <= TimeSpan.Zero)
            {
                throw new ArgumentException(Invariant($"AvailableEndRefreshInterval {options.AvailableEndRefreshInterval} must be above zero."), nameof(options));
            }

            if(TimeSpan.TicksPerDay % options.AvailableEndRefreshInterval.Ticks != 0)
            {
                // the refresh grid starts at each UTC midnight, so an interval that does not divide a day would shift it from day to day
                throw new ArgumentException(Invariant($"AvailableEndRefreshInterval {options.AvailableEndRefreshInterval} must divide a day evenly."), nameof(options));
            }

            return new CachedDatabentoClientOptions
            {
                Databento = options.Databento,
                CacheRoot = options.CacheRoot,
                Role = options.Role,
                Transport = options.Transport,
                EmptyDayPolicy = options.EmptyDayPolicy,
                BypassMissAction = options.BypassMissAction,
                MaxSymbolsPerRequest = options.MaxSymbolsPerRequest,
                SettleDelay = options.SettleDelay,
                CheckAvailabilityFirst = options.CheckAvailabilityFirst,
                AvailableEndRefreshInterval = options.AvailableEndRefreshInterval,
                AvailableEndRefusal = options.AvailableEndRefusal,
                BatchPollInterval = options.BatchPollInterval,
                BatchDownloadFolder = options.BatchDownloadFolder,
                ArchiveIndexMemoryBudget = options.ArchiveIndexMemoryBudget,
                MaxOpenArchiveFiles = options.MaxOpenArchiveFiles,
                OpenParquetFileMemoryBudget = options.OpenParquetFileMemoryBudget,
                MaxSliceDecodesPerRead = options.MaxSliceDecodesPerRead,
                Clock = options.Clock,
                Logger = NonThrowingLogger.Wrap(options.Logger),
            };
        }

        private void OnArchiveFileUnreadable(string path, Exception exception)
        {
            this.logger.ArchiveFileUnreadable(path, ArchiveCatalog.UnreadableRecheckInterval, exception);
            try
            {
                this.ArchiveFileUnreadable?.Invoke(this, new ArchiveFileUnreadableEventArgs(path, exception));
            }
            catch(Exception)
            {
                // the host's handler failing must not fail the read that found the file
            }
        }
    }
}
