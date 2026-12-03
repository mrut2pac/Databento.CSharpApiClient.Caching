using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Databento.CSharpApiClient.Caching.Archive
{
    /// <summary>
    /// The archive files the catalog reads, one open file per path shared by every read of it. A file is let go of when its version is
    /// replaced, when a read fails on the disk, when more than <see cref="MaxOpenFiles"/> are open or they keep more than
    /// <see cref="MaxHeldMemoryBytes"/> (the least recently used first), when no read used it for a whole <see cref="IdleCheckInterval"/>,
    /// or when the pool is disposed; a file let go of closes once the reads under way return it (see <see cref="OpenArchiveFile"/>).
    /// </summary>
    internal sealed class OpenArchiveFiles : IDisposable
    {
        /// <summary>
        /// The most files held open by default, the client's default <see cref="CachedDatabentoClientOptions.MaxOpenArchiveFiles"/>
        /// </summary>
        internal const int DefaultMaxOpenFiles = CachedDatabentoClientOptions.DefaultMaxOpenArchiveFiles;

        /// <summary>
        /// How often the pool looks for idle files: one no read used since the last look is closed, so a file stays open between one and
        /// two intervals after its last read
        /// </summary>
        internal static readonly TimeSpan IdleCheckInterval = TimeSpan.FromMinutes(1);

        private readonly object filesLock = new();

        /// <summary>
        /// The file held for each path
        /// </summary>
        private readonly Dictionary<string, OpenArchiveFile> filesByPath = new(StringComparer.Ordinal);

        private readonly ITimer idleCheckTimer;

        /// <summary>
        /// Counts rents, so the least recently used file can be told apart
        /// </summary>
        private long useCounter;

        /// <summary>
        /// Bytes of heap the files held keep, by their estimate
        /// </summary>
        private long heldMemoryBytes;

        private bool disposed;

        /// <summary>
        /// Files open and not closed yet, held or still in a read's hands
        /// </summary>
        private int openFileCount;

        /// <param name="clock">Runs the look for idle files</param>
        /// <param name="maxOpenFiles">The most files held open</param>
        /// <param name="maxHeldMemoryBytes">Bytes of heap the files held may keep; the file held last is kept even when it alone keeps more</param>
        public OpenArchiveFiles(TimeProvider clock, int maxOpenFiles = DefaultMaxOpenFiles, long maxHeldMemoryBytes = long.MaxValue)
        {
            ArgumentNullException.ThrowIfNull(clock);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxOpenFiles);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxHeldMemoryBytes);

            this.MaxOpenFiles = maxOpenFiles;
            this.MaxHeldMemoryBytes = maxHeldMemoryBytes;
            this.idleCheckTimer = clock.CreateTimer(_ => this.CloseIdleFiles(), null, IdleCheckInterval, IdleCheckInterval);
        }

        /// <summary>
        /// Gets the most files held open; a file in a read's hands stays open past it until the read returns it.
        /// </summary>
        public int MaxOpenFiles { get; }

        /// <summary>
        /// Gets the most bytes of heap the files held may keep, by their estimate: a Parquet file's footer and last decoded row group, while
        /// a DbnPack handle keeps none.
        /// </summary>
        public long MaxHeldMemoryBytes { get; }

        /// <summary>
        /// Gets how many files are open, held or still in a read's hands.
        /// </summary>
        public int OpenFileCount => Volatile.Read(ref this.openFileCount);

        /// <summary>
        /// Rents the file held for a path, opening it when none is held or the one held is closing
        /// </summary>
        /// <param name="path">Full path of the file</param>
        /// <param name="openFile">Opens the file, giving what holds it open</param>
        /// <returns>The file, for one read, which gives it back with <see cref="OpenArchiveFile.ReturnAsync"/></returns>
        /// <exception cref="ObjectDisposedException">The pool is disposed</exception>
        public async Task<OpenArchiveFile> RentAsync(string path, Func<Task<IArchiveFileHandle>> openFile)
        {
            ArgumentNullException.ThrowIfNull(openFile);

            lock(this.filesLock)
            {
                ObjectDisposedException.ThrowIf(this.disposed, this);
                if(this.filesByPath.TryGetValue(path, out OpenArchiveFile held) && held.TryRent())
                {
                    this.MarkUsed(held);
                    return held;
                }
            }

            IArchiveFileHandle handle = await openFile().ConfigureAwait(false);
            OpenArchiveFile file = this.Create(path, handle);
            file.TryRent();
            await this.HoldAsync(file).ConfigureAwait(false);
            return file;
        }

        /// <summary>
        /// Holds a file opened elsewhere, such as by the read of its index, in place of the one held for its path
        /// </summary>
        /// <param name="path">Full path of the file</param>
        /// <param name="handle">What holds the file open, which the pool now closes</param>
        public async ValueTask HoldAsync(string path, IArchiveFileHandle handle)
        {
            ArgumentNullException.ThrowIfNull(handle);
            await this.HoldAsync(this.Create(path, handle)).ConfigureAwait(false);
        }

        /// <summary>
        /// Lets go of the file held for a path, which closes once the reads under way return it
        /// </summary>
        public async ValueTask DropAsync(string path)
        {
            OpenArchiveFile dropped;
            lock(this.filesLock)
            {
                this.RemoveHeld(path, out dropped);
            }

            if(dropped != null)
            {
                await dropped.ReleaseAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Lets go of a file a read rented, unless another file is held for its path by now
        /// </summary>
        public async ValueTask DropAsync(OpenArchiveFile file)
        {
            ArgumentNullException.ThrowIfNull(file);
            lock(this.filesLock)
            {
                if(this.filesByPath.TryGetValue(file.FilePath, out OpenArchiveFile held) && held == file)
                {
                    this.RemoveHeld(file.FilePath, out _);
                }
            }

            await file.ReleaseAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// Lets go of every file, each closing once the reads under way return it, and refuses rents from now on
        /// </summary>
        public void Dispose()
        {
            List<OpenArchiveFile> openArchiveFilesToRelease;
            lock(this.filesLock)
            {
                if(this.disposed)
                {
                    return;
                }

                this.disposed = true;
                openArchiveFilesToRelease = this.filesByPath.Values.ToList();
                this.filesByPath.Clear();
                this.heldMemoryBytes = 0;
            }

            this.idleCheckTimer.Dispose();
            ReleaseAsync(openArchiveFilesToRelease).AsTask().GetAwaiter().GetResult();
        }

        private static async ValueTask ReleaseAsync(IEnumerable<OpenArchiveFile> files)
        {
            foreach(OpenArchiveFile file in files)
            {
                await file.ReleaseAsync().ConfigureAwait(false);
            }
        }

        private OpenArchiveFile Create(string path, IArchiveFileHandle handle)
        {
            Interlocked.Increment(ref this.openFileCount);
            return new OpenArchiveFile(path, handle, () => Interlocked.Decrement(ref this.openFileCount));
        }

        private void MarkUsed(OpenArchiveFile file)
        {
            file.LastUse = ++this.useCounter;
            file.IsUsedSinceIdleCheck = true;
        }

        /// <summary>
        /// Stops holding the file held for a path, if any
        /// </summary>
        private void RemoveHeld(string path, out OpenArchiveFile removed)
        {
            if(this.filesByPath.Remove(path, out removed))
            {
                this.heldMemoryBytes -= removed.Handle.EstimatedMemoryBytes;
            }
        }

        /// <summary>
        /// Holds a file in place of the one held for its path, and lets go of the least recently used beyond <see cref="MaxOpenFiles"/> or
        /// <see cref="MaxHeldMemoryBytes"/>, though never the file just held
        /// </summary>
        private async ValueTask HoldAsync(OpenArchiveFile file)
        {
            List<OpenArchiveFile> openArchiveFilesToRelease = new();
            lock(this.filesLock)
            {
                if(this.disposed)
                {
                    openArchiveFilesToRelease.Add(file);
                }
                else
                {
                    this.RemoveHeld(file.FilePath, out OpenArchiveFile replaced);
                    if(replaced != null)
                    {
                        openArchiveFilesToRelease.Add(replaced);
                    }

                    this.filesByPath[file.FilePath] = file;
                    this.heldMemoryBytes += file.Handle.EstimatedMemoryBytes;
                    this.MarkUsed(file);
                    while((this.filesByPath.Count > this.MaxOpenFiles || this.heldMemoryBytes > this.MaxHeldMemoryBytes) && this.filesByPath.Count > 1)
                    {
                        // the file just held was used last, so it is never the oldest
                        OpenArchiveFile oldest = this.filesByPath.Values.MinBy(held => held.LastUse);
                        this.RemoveHeld(oldest.FilePath, out _);
                        openArchiveFilesToRelease.Add(oldest);
                    }
                }
            }

            await ReleaseAsync(openArchiveFilesToRelease).ConfigureAwait(false);
        }

        /// <summary>
        /// Lets go of every file no read rented since the last look, and starts the next look
        /// </summary>
        private void CloseIdleFiles()
        {
            List<OpenArchiveFile> openArchiveFilesToRelease = new();
            lock(this.filesLock)
            {
                foreach(OpenArchiveFile file in this.filesByPath.Values.ToList())
                {
                    if(!file.IsUsedSinceIdleCheck)
                    {
                        this.RemoveHeld(file.FilePath, out _);
                        openArchiveFilesToRelease.Add(file);
                    }

                    file.IsUsedSinceIdleCheck = false;
                }
            }

            try
            {
                ReleaseAsync(openArchiveFilesToRelease).AsTask().GetAwaiter().GetResult();
            }
            catch(Exception)
            {
                // a timer's exception would end the process, and a close that failed leaves nothing to undo
            }
        }
    }
}
