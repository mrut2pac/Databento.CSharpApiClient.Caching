using System.Collections.Generic;

namespace Databento.CSharpApiClient.Caching.Cache
{
    /// <summary>
    /// One schema's month folder as a request finds it. Its archive files are looked at the first time they are asked for, so a request served
    /// from day files alone never touches the folder, and a request reading many of its days looks once. The look reuses the folder's
    /// listing kept from earlier requests while the folder's last-write time shows no change since, and lists it otherwise; the request then
    /// keeps that listing until it finds it stale, whatever other requests list meanwhile. Day files are not listed: a read opens its day
    /// file by name.
    /// </summary>
    internal sealed class CacheMonthFolder
    {
        private readonly object sync = new();

        private readonly MonthFolderListing listing;

        /// <summary>
        /// Whether this request has looked at the archive files yet
        /// </summary>
        private bool looked;

        /// <summary>
        /// The listing this request uses, or <c>null</c> until it looks, and once it found the listing stale
        /// </summary>
        private IReadOnlyList<string> archiveFiles;

        /// <summary>
        /// Which listing of the folder <see cref="archiveFiles"/> is
        /// </summary>
        private long generation;

        /// <summary>
        /// Creates a folder with a listing of its own, shared with no other request, as tests read one
        /// </summary>
        public CacheMonthFolder(string cacheRoot, string dataset, string schema, int year, int month, string cutoff)
            : this(dataset, schema, year, month, cutoff, new MonthFolderListing(DayFileName.GetMonthDirectory(cacheRoot, dataset, schema, year, month)))
        {
        }

        /// <summary>
        /// Creates a request's view of a folder whose listing is kept across requests
        /// </summary>
        public CacheMonthFolder(string dataset, string schema, int year, int month, string cutoff, MonthFolderListing listing)
        {
            this.Dataset = dataset;
            this.Schema = schema;
            this.Year = year;
            this.Month = month;
            this.Cutoff = cutoff;
            this.listing = listing;
        }

        /// <summary>
        /// Gets the Databento dataset of the folder.
        /// </summary>
        public string Dataset { get; }

        /// <summary>
        /// Gets the Databento schema of the folder.
        /// </summary>
        public string Schema { get; }

        /// <summary>
        /// Gets the year of the folder.
        /// </summary>
        public int Year { get; }

        /// <summary>
        /// Gets the month of the folder, 1 to 12.
        /// </summary>
        public int Month { get; }

        /// <summary>
        /// Gets the day cutoff tag of the cache.
        /// </summary>
        public string Cutoff { get; }

        /// <summary>
        /// Gets the folder's path.
        /// </summary>
        public string DirectoryPath => this.listing.DirectoryPath;

        /// <summary>
        /// Gets the full paths of the folder's archive files as this request listed them; its first look lists them again when the folder may
        /// have changed since the kept listing. Empty while the folder does not exist. A folder that cannot be listed throws, as any other I/O
        /// failure does.
        /// </summary>
        public IReadOnlyList<string> ArchiveFiles
        {
            get
            {
                lock(this.sync)
                {
                    if(this.archiveFiles == null)
                    {
                        if(!this.looked)
                        {
                            this.listing.DropIfChanged();
                            this.looked = true;
                        }

                        this.archiveFiles = this.listing.Get(out this.generation);
                    }

                    return this.archiveFiles;
                }
            }
        }

        /// <summary>
        /// Lists the archive files again on the next look when the folder may have changed since this request's listing: another request has
        /// listed it since, its last-write time has moved, or the listing was taken so soon after its last change that another change could
        /// share its timestamp
        /// </summary>
        /// <returns><c>true</c> when the next look takes another listing; <c>false</c> before the request first looked</returns>
        public bool DropListingIfChanged()
        {
            lock(this.sync)
            {
                if(!this.looked)
                {
                    return false;
                }

                if(this.archiveFiles == null || this.listing.Generation != this.generation || this.listing.DropIfChanged())
                {
                    this.archiveFiles = null;
                    return true;
                }

                return false;
            }
        }

        /// <summary>
        /// Lists the archive files again on the next look, for a file of this request's listing found gone; a newer listing another request
        /// took is used as it is
        /// </summary>
        public void DropListing()
        {
            lock(this.sync)
            {
                if(this.archiveFiles != null)
                {
                    this.listing.Drop(this.generation);
                    this.archiveFiles = null;
                }
            }
        }
    }
}
