using System;
using System.IO;

namespace Databento.CSharpApiClient.Caching.Cache
{
    /// <summary>
    /// The exclusive lock a run over the cache's archive files holds on its root: a compaction, a backup, a restore, an unpack or a verify. It is the file <c>cache.lock</c> in the root,
    /// held open with no sharing and deleted when it is closed, so the lock is released however the process ends.
    /// </summary>
    internal sealed class CacheRootLock : IDisposable
    {
        /// <summary>
        /// Name of the lock file in the cache root
        /// </summary>
        public const string FileName = "cache.lock";

        private readonly FileStream lockFileStream;

        private CacheRootLock(FileStream lockFileStream)
        {
            this.lockFileStream = lockFileStream;
        }

        /// <summary>
        /// Takes the lock of a cache root
        /// </summary>
        /// <param name="cacheRoot">Cache root, which exists</param>
        /// <param name="refused">What is refused when the lock is held, for the message, e.g. "the compaction"</param>
        /// <returns>The lock, released when disposed</returns>
        /// <exception cref="InvalidOperationException">The lock cannot be taken, as when another run holds it</exception>
        public static CacheRootLock Take(string cacheRoot, string refused)
        {
            string path = GetPath(cacheRoot);
            try
            {
                return new CacheRootLock(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose));
            }
            catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException)
            {
                throw new InvalidOperationException(
                    Invariant($"{path} cannot be taken, so {refused} does not start: another compaction, backup, restore, unpack or verify of the cache may hold it. {ex.Message}"),
                    ex);
            }
        }

        /// <summary>
        /// Gets whether a path is one of a cache root's lock files: this lock's, or the owner's <see cref="CacheOwnerLock"/>
        /// </summary>
        public static bool IsLockFile(string path)
        {
            string name = Path.GetFileName(path);
            return string.Equals(name, FileName, StringComparison.Ordinal) || string.Equals(name, CacheOwnerLock.FileName, StringComparison.Ordinal);
        }

        public void Dispose()
        {
            this.lockFileStream.Dispose();
        }

        private static string GetPath(string cacheRoot)
        {
            return Path.Combine(cacheRoot, FileName);
        }
    }
}
