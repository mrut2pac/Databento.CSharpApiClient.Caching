using System;
using System.IO;
using System.Threading.Tasks;

using Microsoft.Win32.SafeHandles;

namespace Databento.CSharpApiClient.Caching.Archive.DbnPack
{
    /// <summary>
    /// The handle of a DbnPack file the archive catalog keeps open, apart from the file's index, which the catalog keeps in its own cache
    /// under the memory budget. Reads of it are positional, so concurrent reads share it.
    /// </summary>
    internal sealed class DbnPackFileHandle : IArchiveFileResource
    {
        private DbnPackFileHandle(SafeFileHandle handle)
        {
            this.Handle = handle;
        }

        /// <summary>
        /// Gets the handle.
        /// </summary>
        public SafeFileHandle Handle { get; }

        /// <summary>
        /// Gets 0: the file's indexes are kept apart, under the memory budget of indexes.
        /// </summary>
        public long EstimatedMemoryBytes => 0;

        /// <summary>
        /// Opens a file for positional reads
        /// </summary>
        /// <exception cref="FileNotFoundException">The file is gone</exception>
        public static DbnPackFileHandle Open(string path)
        {
            return new DbnPackFileHandle(DbnPackReader.OpenHandle(path));
        }

        /// <summary>
        /// Holds a handle opened elsewhere, which this object now closes
        /// </summary>
        public static DbnPackFileHandle Hold(SafeFileHandle handle)
        {
            ArgumentNullException.ThrowIfNull(handle);
            return new DbnPackFileHandle(handle);
        }

        public ValueTask DisposeAsync()
        {
            this.Handle.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
