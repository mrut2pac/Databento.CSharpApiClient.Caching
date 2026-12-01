using System;
using System.IO;

namespace Databento.CSharpApiClient.Caching.Cache
{
    /// <summary>
    /// The exclusive lock a cache's owner holds on its root while it lives, so two processes never download into one cache: the file
    /// <c>owner.lock</c> in the root, held open with no sharing and deleted when it is closed, so the lock is released however the process
    /// ends. Apart from <see cref="CacheRootLock"/>, which a compaction, a backup or a restore holds for a run.
    /// </summary>
    internal sealed class CacheOwnerLock : IDisposable
    {
        /// <summary>
        /// Name of the lock file in the cache root
        /// </summary>
        public const string FileName = "owner.lock";

        private readonly FileStream file;

        private CacheOwnerLock(FileStream file)
        {
            this.file = file;
        }

        /// <summary>
        /// Takes the owner's lock of a cache root, creating the root when it is missing
        /// </summary>
        /// <param name="cacheRoot">Cache root</param>
        /// <returns>The lock, released when disposed</returns>
        /// <exception cref="InvalidOperationException">The lock cannot be taken, as when another owner holds it or the root cannot be written</exception>
        public static CacheOwnerLock Take(string cacheRoot)
        {
            string path = GetPath(cacheRoot);
            try
            {
                Directory.CreateDirectory(cacheRoot);
                return new CacheOwnerLock(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose));
            }
            catch(UnauthorizedAccessException ex)
            {
                throw new InvalidOperationException(Invariant($"{path} cannot be created, so the cached client does not open as the cache's owner: the cache root cannot be written, as on a read-only copy. Open it as {nameof(CacheRole.Reader)} to read it. {ex.Message}"), ex);
            }
            catch(IOException ex)
            {
                throw new InvalidOperationException(Invariant($"{path} cannot be taken, so the cached client does not open as the cache's owner: another owner of the cache may be running, in this process or another. Open it as {nameof(CacheRole.Reader)} to read beside it. {ex.Message}"), ex);
            }
        }

        /// <summary>
        /// Gets whether something holds a cache root's owner lock. Windows and Linux both lock it for other processes; a file system that
        /// takes no locks, such as some network mounts, or <c>DOTNET_SYSTEM_IO_DISABLEFILELOCKING</c>, shows only a holder in this process.
        /// </summary>
        public static bool IsHeld(string cacheRoot)
        {
            string path = GetPath(cacheRoot);
            try
            {
                using(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    return false;
                }
            }
            catch(Exception ex) when(ex is FileNotFoundException || ex is DirectoryNotFoundException)
            {
                return false;
            }
            catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException)
            {
                return true;
            }
        }

        public void Dispose()
        {
            this.file.Dispose();
        }

        private static string GetPath(string cacheRoot)
        {
            return Path.Combine(cacheRoot, FileName);
        }
    }
}
