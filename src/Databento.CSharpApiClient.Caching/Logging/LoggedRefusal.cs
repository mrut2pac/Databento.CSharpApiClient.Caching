using System;

using Databento.CSharpApiClient.Caching.Cache;

namespace Databento.CSharpApiClient.Caching.Logging
{
    /// <summary>
    /// The refusals of one run over a cache: each is logged where it is thrown and noted, so the run's outermost catch tells it from a
    /// failure and does not log it again
    /// </summary>
    internal sealed class LoggedRefusal
    {
        private readonly string cacheRoot;

        private readonly string runName;

        private readonly Action<string> logRefusal;

        /// <param name="cacheRoot">The cache root the run is over</param>
        /// <param name="runName">The run as its refusals name it, such as <c>the compaction</c></param>
        /// <param name="logRefusal">Logs a refusal's message</param>
        public LoggedRefusal(string cacheRoot, string runName, Action<string> logRefusal)
        {
            this.cacheRoot = cacheRoot;
            this.runName = runName;
            this.logRefusal = logRefusal;
        }

        /// <summary>
        /// Gets the refusal thrown, or <c>null</c> while there is none.
        /// </summary>
        public Exception Exception { get; private set; }

        /// <summary>
        /// Logs a refusal about to be thrown and notes it
        /// </summary>
        /// <returns>The refusal, to throw</returns>
        public Exception Refuse(Exception exception)
        {
            this.logRefusal(exception.Message);
            this.Exception = exception;
            return exception;
        }

        /// <summary>
        /// Refuses a cache being restored, or one a restore stopped before it finished
        /// </summary>
        public void ThrowIfRestoring()
        {
            try
            {
                CacheRestoreMarker.ThrowIfPresent(this.cacheRoot, this.runName);
            }
            catch(InvalidOperationException ex)
            {
                this.Refuse(ex);
                throw;
            }
        }

        /// <summary>
        /// Takes the cache root's lock, refusing when another run holds it
        /// </summary>
        public CacheRootLock TakeLock()
        {
            try
            {
                return CacheRootLock.Take(this.cacheRoot, this.runName);
            }
            catch(InvalidOperationException ex)
            {
                this.Refuse(ex);
                throw;
            }
        }

        /// <summary>
        /// Tells whether an exception is the refusal noted
        /// </summary>
        public bool IsNotedRefusal(Exception exception)
        {
            return ReferenceEquals(exception, this.Exception);
        }
    }
}
