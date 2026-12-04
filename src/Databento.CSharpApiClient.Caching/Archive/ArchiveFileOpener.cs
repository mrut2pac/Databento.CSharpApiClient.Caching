using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.DataModel;

namespace Databento.CSharpApiClient.Caching.Archive
{
    /// <summary>
    /// Opens an archive file in the format its extension names
    /// </summary>
    internal static class ArchiveFileOpener
    {
        /// <summary>
        /// Opens a file and reads its index
        /// </summary>
        /// <typeparam name="TSource">Record interface</typeparam>
        /// <typeparam name="TRecord">Record type a read returns</typeparam>
        /// <param name="path">Full path of the file</param>
        /// <param name="dayFileFormat">The schema's day files, which say how its records are read in each format</param>
        /// <param name="maxSliceDecodesPerRead">How many of a day's slices one read of a DbnPack file decodes at once; <c>null</c> for the
        /// client's default</param>
        /// <param name="clock">The clock the waits go by while another handle holds the file (<see cref="HeldFileRetry"/>); <c>null</c>
        /// for the system's</param>
        /// <param name="cancellationToken">Cancellation token, which ends such a wait</param>
        /// <returns>The open file</returns>
        /// <exception cref="FileNotFoundException">The file is gone</exception>
        /// <exception cref="InvalidDataException">The file's extension is no format's, or the file is not of that format and schema</exception>
        /// <exception cref="IOException">Another handle still holds the file after the last try, or it cannot be read</exception>
        public static async Task<IArchiveFileReader<TRecord>> OpenAsync<TSource, TRecord>(
            string path,
            DayFileFormat<TSource, TRecord> dayFileFormat,
            int? maxSliceDecodesPerRead = null,
            TimeProvider clock = null,
            CancellationToken cancellationToken = default)
            where TSource : class, IRecord
            where TRecord : class, TSource
        {
            if(!ArchiveFileName.TryGetFormat(path, out ArchiveFormat archiveFormat))
            {
                throw new InvalidDataException(Invariant($"{Path.GetFileName(path)} is of no archive format."));
            }

            return await HeldFileRetry.RunAsync<IArchiveFileReader<TRecord>>(
                async () => archiveFormat switch
                {
                    ArchiveFormat.Parquet => await ArchiveFile.OpenAsync(path, dayFileFormat.RecordSchema).ConfigureAwait(false),
                    ArchiveFormat.DbnPack => await DbnPackArchiveReader<TSource, TRecord>.OpenAsync(
                        path,
                        dayFileFormat,
                        maxSliceDecodesPerRead ?? CachedDatabentoClientOptions.DefaultMaxSliceDecodesPerRead).ConfigureAwait(false),
                    _ => throw new InvalidDataException(Invariant($"{Path.GetFileName(path)} is of archive format {archiveFormat}, which this build does not read.")),
                },
                clock,
                cancellationToken).ConfigureAwait(false);
        }
    }
}
