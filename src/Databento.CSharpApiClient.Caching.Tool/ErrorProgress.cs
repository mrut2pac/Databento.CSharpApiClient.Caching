using System;
using System.IO;

namespace Databento.CSharpApiClient.Caching.Tool
{
    /// <summary>
    /// A library progress written as a line each to the error output, so it stays out of a report or records piped from the output
    /// </summary>
    /// <typeparam name="T">The library's progress type</typeparam>
    internal sealed class ErrorProgress<T> : IProgress<T>
    {
        private readonly object writeLock = new();

        private readonly TextWriter error;

        private readonly Func<T, string> formatLine;

        private ErrorProgress(TextWriter error, Func<T, string> formatLine)
        {
            this.error = error;
            this.formatLine = formatLine;
        }

        /// <summary>
        /// Creates a progress, or <c>null</c> when progress is not written
        /// </summary>
        /// <param name="context">Where the tool writes</param>
        /// <param name="quiet">Whether progress is left out</param>
        /// <param name="formatLine">Writes one progress as a line, or <c>null</c> for none</param>
        public static ErrorProgress<T> Create(ToolContext context, bool quiet, Func<T, string> formatLine)
        {
            return quiet ? null : new ErrorProgress<T>(context.Error, formatLine);
        }

        public void Report(T value)
        {
            string line = this.formatLine(value);
            if(line == null)
            {
                return;
            }

            // the library reports from parallel groups
            lock(this.writeLock)
            {
                this.error.WriteLine(line);
            }
        }
    }
}
