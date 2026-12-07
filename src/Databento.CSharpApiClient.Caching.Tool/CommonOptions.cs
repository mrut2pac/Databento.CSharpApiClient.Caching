using System.CommandLine;

namespace Databento.CSharpApiClient.Caching.Tool
{
    /// <summary>
    /// The options every command takes, given before or after the command's name
    /// </summary>
    internal sealed class CommonOptions
    {
        /// <summary>
        /// Gets the cache root option.
        /// </summary>
        public Option<string> CacheRoot { get; } = new("--cache-root")
        {
            Description = "The cache's root folder. Default: the DATABENTO_CACHE_ROOT environment variable, else the current folder or the nearest one above it holding metadata.json.",
            Recursive = true,
        };

        /// <summary>
        /// Gets the option that writes the report as JSON.
        /// </summary>
        public Option<bool> Json { get; } = new("--json")
        {
            Description = "Write the report as JSON, the library's report object as it is. For show, write the records as JSON lines.",
            Recursive = true,
        };

        /// <summary>
        /// Gets the option that writes no progress.
        /// </summary>
        public Option<bool> Quiet { get; } = new("--quiet", "-q")
        {
            Description = "Write no progress to the error output.",
            Recursive = true,
        };
    }
}
