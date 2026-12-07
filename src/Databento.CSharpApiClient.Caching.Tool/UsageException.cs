using System;

namespace Databento.CSharpApiClient.Caching.Tool
{
    /// <summary>
    /// Arguments that parse but do not fit together, or a confirmation that cannot be asked for, reported with <see cref="ExitCode.Usage"/>
    /// </summary>
    internal sealed class UsageException : Exception
    {
        public UsageException(string message)
            : base(message)
        {
        }
    }
}
