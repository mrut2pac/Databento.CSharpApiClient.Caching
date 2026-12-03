using System;
using System.Threading;
using System.Threading.Tasks;

namespace Databento.CSharpApiClient.Caching.Archive
{
    /// <summary>
    /// An archive file held open by <see cref="OpenArchiveFiles"/>, closed once its reference count reaches 0. The pool holds one reference
    /// and each read one more while it runs, so a file the pool lets go of stays open for the reads under way, and a file whose count
    /// reached 0 is never rented again.
    /// </summary>
    internal sealed class OpenArchiveFile
    {
        /// <summary>
        /// Told once the file is closed
        /// </summary>
        private readonly Action onClosed;

        /// <summary>
        /// The pool's reference, while it holds the file, and one per read under way
        /// </summary>
        private int referenceCount = 1;

        /// <summary>
        /// 1 once the pool gave up its reference
        /// </summary>
        private int poolReferenceReleased;

        public OpenArchiveFile(string path, IArchiveFileHandle handle, Action onClosed)
        {
            this.FilePath = path;
            this.Handle = handle;
            this.onClosed = onClosed;
        }

        /// <summary>
        /// Gets the full path of the file.
        /// </summary>
        public string FilePath { get; }

        /// <summary>
        /// Gets what holds the file open: a <see cref="DbnPack.DbnPackFileHandle"/>, or the reader of a Parquet file, which holds its handle.
        /// </summary>
        public IArchiveFileHandle Handle { get; }

        /// <summary>
        /// Gets or sets the pool's use count at the last rent, larger meaning more recent.
        /// </summary>
        public long LastUse { get; set; }

        /// <summary>
        /// Gets or sets whether a read rented the file since the pool's last look for idle files.
        /// </summary>
        public bool IsUsedSinceIdleCheck { get; set; } = true;

        /// <summary>
        /// Takes a reference for a read, unless the count already reached 0 and the file is closed or closing
        /// </summary>
        /// <returns>Whether the read holds a reference, to give back with <see cref="ReturnAsync"/></returns>
        public bool TryRent()
        {
            int count = Volatile.Read(ref this.referenceCount);
            while(count > 0)
            {
                int seen = Interlocked.CompareExchange(ref this.referenceCount, count + 1, count);
                if(seen == count)
                {
                    return true;
                }

                count = seen;
            }

            return false;
        }

        /// <summary>
        /// Gives back a read's reference, closing the file when it was the last
        /// </summary>
        public async ValueTask ReturnAsync()
        {
            if(Interlocked.Decrement(ref this.referenceCount) == 0)
            {
                try
                {
                    await this.Handle.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    this.onClosed();
                }
            }
        }

        /// <summary>
        /// Gives back the pool's reference, once whatever the calls: the file closes now, or when the last read under way returns its own
        /// </summary>
        public ValueTask ReleaseAsync()
        {
            return Interlocked.Exchange(ref this.poolReferenceReleased, 1) == 0 ? this.ReturnAsync() : ValueTask.CompletedTask;
        }
    }
}
