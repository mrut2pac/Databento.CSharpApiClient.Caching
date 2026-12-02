using System;
using System.Collections.Concurrent;
using System.Threading;

namespace Databento.CSharpApiClient.Caching.Cache
{
    /// <summary>
    /// Pools zstd contexts (a <c>Compressor</c> or <c>Decompressor</c>), each serving one call at a time. A caller never waits: an empty
    /// pool creates a context. The pool keeps at most its cap, so a burst of parallel calls leaves no more native memory behind than that;
    /// a context returned to a full pool is disposed.
    /// </summary>
    /// <typeparam name="TContext">The zstd context type</typeparam>
    internal sealed class ZstdContextPool<TContext>
        where TContext : class, IDisposable
    {
        private readonly Func<TContext> createContext;

        private readonly int maxPooledCount;

        private readonly ConcurrentQueue<TContext> pooledContexts = new();

        /// <summary>
        /// How many contexts the queue holds or has been promised by a return under way; kept beside the queue, as counting a concurrent
        /// queue is not free
        /// </summary>
        private int pooledCount;

        /// <summary>
        /// Creates a pool
        /// </summary>
        /// <param name="createContext">Creates a context when the pool has none</param>
        /// <param name="maxPooledCount">The most contexts the pool keeps</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxPooledCount"/> is below 1</exception>
        public ZstdContextPool(Func<TContext> createContext, int maxPooledCount)
        {
            ArgumentNullException.ThrowIfNull(createContext);
            ArgumentOutOfRangeException.ThrowIfLessThan(maxPooledCount, 1);
            this.createContext = createContext;
            this.maxPooledCount = maxPooledCount;
        }

        /// <summary>
        /// Gets how many contexts the pool holds
        /// </summary>
        public int PooledCount => Volatile.Read(ref this.pooledCount);

        /// <summary>
        /// Takes a pooled context, or creates one when the pool has none
        /// </summary>
        /// <returns>The context, for this caller alone until it is returned</returns>
        public TContext Rent()
        {
            if(this.pooledContexts.TryDequeue(out TContext pooledContext))
            {
                Interlocked.Decrement(ref this.pooledCount);
                return pooledContext;
            }

            return this.createContext();
        }

        /// <summary>
        /// Gives a context back after a one-shot call (<c>Wrap</c> or <c>Unwrap</c>), whether it succeeded or threw: zstd resets a context at
        /// the start of every one-shot call, so a failed one leaves nothing behind. A context a <c>DecompressionStream</c> failed on is not
        /// given back but disposed, as the next stream on it fails too. A context the full pool cannot keep is disposed.
        /// </summary>
        /// <param name="rentedContext">The context <see cref="Rent"/> gave</param>
        public void Return(TContext rentedContext)
        {
            if(Interlocked.Increment(ref this.pooledCount) <= this.maxPooledCount)
            {
                this.pooledContexts.Enqueue(rentedContext);
                return;
            }

            Interlocked.Decrement(ref this.pooledCount);
            rentedContext.Dispose();
        }
    }
}
