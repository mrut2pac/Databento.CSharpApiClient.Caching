using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Databento.CSharpApiClient.Caching.Cache;

namespace Databento.CSharpApiClient.Caching.Backup
{
    /// <summary>
    /// Checks the folders a backup or a restore works in before it touches any of them
    /// </summary>
    internal static class BackupFolders
    {
        /// <summary>
        /// Throws when one of the folders holds another: a backup taking itself in, or a staging folder emptied over the cache or a backup, would destroy what it is meant to keep.
        /// A local store's folder counts as one of them.
        /// </summary>
        /// <param name="paramName">The name of the options parameter, for the exception</param>
        /// <param name="store">The backup store</param>
        /// <param name="folders">The cache root and the staging folder</param>
        /// <exception cref="ArgumentException">One folder holds another</exception>
        public static void ThrowIfOverlapping(string paramName, IBackupStore store, params string[] folders)
        {
            List<string> all = folders.ToList();
            if(store is LocalDirectoryBackupStore local)
            {
                all.Add(local.Location);
            }

            for(int i = 0; i < all.Count; ++i)
            {
                if(all.Where((other, j) => j != i).Any(other => CacheFolders.IsInside(all[i], other)))
                {
                    throw new ArgumentException(Invariant($"The cache root, the staging folder and the backup folder must not hold one another: {string.Join(", ", all)}."), paramName);
                }
            }
        }

        /// <summary>
        /// Deletes the staging folder a run created, which it has emptied; a folder that was there before the run is never touched, as it may be the caller's, shared, or a link
        /// to another drive
        /// </summary>
        /// <param name="folder">The staging folder</param>
        /// <param name="createdByTheRun">Whether the run created it</param>
        /// <returns>The folder, with what is left in it, when the run created it and files are left in it; <c>null</c> when it was deleted, was gone, or was there before</returns>
        public static LeftFolder DeleteCreatedFolder(string folder, bool createdByTheRun)
        {
            if(!createdByTheRun)
            {
                return null;
            }

            try
            {
                // not recursive: it deletes the folder only when empty, and throws when it holds anything or is gone, with no window between a check and the delete
                Directory.Delete(folder);
                return null;
            }
            catch(DirectoryNotFoundException)
            {
                return null;
            }
            catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException)
            {
                return Measure(folder);
            }
        }

        private static LeftFolder Measure(string folder)
        {
            int fileCount = 0;
            long totalBytes = 0;
            try
            {
                foreach(FileInfo file in new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories))
                {
                    ++fileCount;
                    totalBytes += file.Length;
                }
            }
            catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException)
            {
                // what could be listed is told
            }

            return new LeftFolder(Path.GetFullPath(folder), fileCount, totalBytes);
        }
    }
}
