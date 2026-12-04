using System;
using System.IO;

namespace Databento.CSharpApiClient.Caching.Cache
{
    /// <summary>
    /// The exclusive lock a cache's owner holds on its root while it lives, so two processes never download into one cache: the file
    /// <c>owner.lock</c> in the root, held open with no sharing and deleted when it is closed, so the lock is released however the process
    /// ends. A restore holds it too while it runs, as it replaces the cache. Apart from <see cref="CacheRootLock"/>, which a compaction,
    /// a backup or a restore holds for a run.
    /// </summary>
    internal sealed class CacheOwnerLock : IDisposable
    {
        /// <summary>
        /// Name of the lock file in the cache root
        /// </summary>
        public const string FileName = "owner.lock";

        private readonly FileStream lockFileStream;

        private CacheOwnerLock(FileStream lockFileStream)
        {
            this.lockFileStream = lockFileStream;
        }

        /// <summary>
        /// Takes the owner's lock of a cache root for a cached client, creating the root when it is missing
        /// </summary>
        /// <param name="cacheRoot">Cache root</param>
        /// <returns>The lock, released when disposed</returns>
        /// <exception cref="InvalidOperationException">The lock cannot be taken, as when another owner or a restore holds it or the root
        /// cannot be written</exception>
        public static CacheOwnerLock Take(string cacheRoot)
        {
            string path = GetPath(cacheRoot);
            try
            {
                return Open(cacheRoot);
            }
            catch(IOException ex) when(CacheRestoreMarker.Exists(cacheRoot))
            {
                throw new InvalidOperationException(
                    Invariant($"{path} is held by a restore of the cache, so the cached client does not open: a restore is in progress. Open it once the restore has finished. {ex.Message}"),
                    ex);
            }
            catch(UnauthorizedAccessException ex)
            {
                throw new InvalidOperationException(
                    Invariant($"{path} cannot be created, so the cached client does not open as the cache's owner: the cache root cannot be written, as on a read-only copy. Open it ")
                        + Invariant($"as {nameof(CacheRole.Reader)} to read it. {ex.Message}"),
                    ex);
            }
            catch(IOException ex)
            {
                throw new InvalidOperationException(
                    Invariant($"{path} cannot be taken, so the cached client does not open as the cache's owner: another owner of the cache may be running, in this process or another. Open it ")
                        + Invariant($"as {nameof(CacheRole.Reader)} to read beside it. {ex.Message}"),
                    ex);
            }
        }

        /// <summary>
        /// Opens the owner's lock of a cache root, creating the root when it is missing, and throws as opening the file does
        /// </summary>
        /// <param name="cacheRoot">Cache root</param>
        /// <returns>The lock, released when disposed</returns>
        /// <exception cref="IOException">Something else holds the lock</exception>
        /// <exception cref="UnauthorizedAccessException">The cache root cannot be written</exception>
        public static CacheOwnerLock Open(string cacheRoot)
        {
            Directory.CreateDirectory(cacheRoot);
            return new CacheOwnerLock(new FileStream(GetPath(cacheRoot), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose));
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
