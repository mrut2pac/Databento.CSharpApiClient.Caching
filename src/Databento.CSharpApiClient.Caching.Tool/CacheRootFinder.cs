using System;
using System.IO;

namespace Databento.CSharpApiClient.Caching.Tool
{
    /// <summary>
    /// Finds the cache root a command works on: the one given with <c>--cache-root</c>, else the <c>DATABENTO_CACHE_ROOT</c> environment variable,
    /// else the current folder or the nearest folder above it that holds a cache's <c>metadata.json</c>
    /// </summary>
    internal static class CacheRootFinder
    {
        /// <summary>
        /// The environment variable naming the cache root
        /// </summary>
        public const string EnvironmentVariable = "DATABENTO_CACHE_ROOT";

        private const string MetadataFileName = "metadata.json";

        /// <summary>
        /// Finds the cache root
        /// </summary>
        /// <param name="given">The root given on the command line, or <c>null</c></param>
        /// <param name="environmentRoot">The environment variable's value, or <c>null</c></param>
        /// <param name="currentDirectory">The folder the tool runs in</param>
        /// <returns>The root's full path, or <c>null</c> when none is given and no folder from the current one up holds a cache</returns>
        public static string Find(string given, string environmentRoot, string currentDirectory)
        {
            if(!string.IsNullOrWhiteSpace(given))
            {
                return Path.GetFullPath(given, currentDirectory);
            }

            if(!string.IsNullOrWhiteSpace(environmentRoot))
            {
                return Path.GetFullPath(environmentRoot, currentDirectory);
            }

            for(DirectoryInfo folder = new(currentDirectory); folder != null; folder = folder.Parent)
            {
                if(File.Exists(Path.Combine(folder.FullName, MetadataFileName)))
                {
                    return folder.FullName;
                }
            }

            return null;
        }
    }
}
