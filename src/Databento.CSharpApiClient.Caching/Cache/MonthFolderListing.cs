using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

using Databento.CSharpApiClient.Caching.Archive;

namespace Databento.CSharpApiClient.Caching.Cache
{
    /// <summary>
    /// A month folder's archive files as last listed, kept for as long as the folder's last-write time shows no change since. Compaction and
    /// unpack publish and retire archive files by creating, renaming or deleting them in the folder, each of which moves that time.
    /// </summary>
    internal sealed class MonthFolderListing
    {
        /// <summary>
        /// How soon after the folder's last change a listing may have missed a change in the same tick of its last-write time
        /// </summary>
        private static readonly TimeSpan TimestampResolution = TimeSpan.FromSeconds(2);

        private readonly object sync = new();

        private readonly Action onListed;

        private IReadOnlyList<string> archiveFiles;

        /// <summary>
        /// The folder's last-write time read just before the last listing
        /// </summary>
        private DateTime listedWriteTimeUtc;

        /// <summary>
        /// When the last listing was taken, by the system clock rather than the options' time provider, since it is held against the file
        /// system's timestamps
        /// </summary>
        private DateTime listedAtUtc;

        /// <summary>
        /// How many listings were taken
        /// </summary>
        private long generation;

        /// <param name="directoryPath">The month folder's path</param>
        /// <param name="onListed">Called each time the folder is listed, for tests</param>
        public MonthFolderListing(string directoryPath, Action onListed = null)
        {
            this.DirectoryPath = directoryPath;
            this.onListed = onListed;
        }

        /// <summary>
        /// Gets the folder's path.
        /// </summary>
        public string DirectoryPath { get; }

        /// <summary>
        /// Gets which listing is the current one: it moves each time the folder is listed.
        /// </summary>
        public long Generation => Interlocked.Read(ref this.generation);

        /// <summary>
        /// Gets the full paths of the folder's archive files as last listed, listing them when there is no listing, and which listing that is.
        /// Empty while the folder does not exist; a folder that cannot be listed throws, as any other I/O failure does.
        /// </summary>
        /// <param name="generation">Which listing the paths are, read with them</param>
        public IReadOnlyList<string> Get(out long generation)
        {
            lock(this.sync)
            {
                if(this.archiveFiles == null)
                {
                    this.onListed?.Invoke();
                    this.listedWriteTimeUtc = Directory.GetLastWriteTimeUtc(this.DirectoryPath);
                    this.listedAtUtc = DateTime.UtcNow;
                    try
                    {
                        this.archiveFiles = ArchiveFileName.ListArchiveFiles(this.DirectoryPath);
                    }
                    catch(DirectoryNotFoundException)
                    {
                        this.archiveFiles = Array.Empty<string>();
                    }

                    Interlocked.Increment(ref this.generation);
                }

                generation = this.generation;
                return this.archiveFiles;
            }
        }

        /// <summary>
        /// Drops the listing when the folder may have changed since it was taken: its last-write time has moved, or the listing was taken so
        /// soon after its last change that another change could share its timestamp
        /// </summary>
        /// <returns><c>true</c> when the next look lists the archive files again, as it does when there is no listing</returns>
        public bool DropIfChanged()
        {
            lock(this.sync)
            {
                if(this.archiveFiles == null)
                {
                    return true;
                }

                bool changed = Directory.GetLastWriteTimeUtc(this.DirectoryPath) !=this.listedWriteTimeUtc
                    || this.listedAtUtc - this.listedWriteTimeUtc < TimestampResolution;
                if(changed)
                {
                    this.archiveFiles = null;
                }

                return changed;
            }
        }

        /// <summary>
        /// Drops a listing a file of which was found gone, unless another request has already replaced it
        /// </summary>
        /// <param name="listingGeneration">Which listing the file was found missing from</param>
        public void Drop(long listingGeneration)
        {
            lock(this.sync)
            {
                if(this.generation == listingGeneration)
                {
                    this.archiveFiles = null;
                }
            }
        }
    }
}
