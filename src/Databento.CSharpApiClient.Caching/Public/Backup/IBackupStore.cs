using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// Keeps the backups of a cache under each backup's name (its start, UTC, <c>yyyyMMddTHHmmss</c>): one tar each, or several parts numbered from 1 when
    /// <see cref="CacheBackupOptions.MaxTarBytes"/> splits it, every tar with its SHA-256. A backup is in the store whole or not at all: a reader never sees one half put or half deleted.
    /// </summary>
    public interface IBackupStore
    {
        /// <summary>
        /// Gets where the store keeps its backups, for messages and reports.
        /// </summary>
        string Location { get; }

        /// <summary>
        /// Puts a finished backup into the store, its parts in order; on return it is there whole, every part, and on a failure nothing of it is.
        /// </summary>
        /// <param name="name">The backup's name; one the store already holds is refused</param>
        /// <param name="parts">The backup's tars, part 1 first; one part for a backup that is not split</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <exception cref="NotSupportedException">The store keeps a backup as one tar only, and it is given several parts</exception>
        Task PutAsync(string name, IReadOnlyList<BackupPart> parts, CancellationToken cancellationToken = default);

        /// <summary>
        /// Lists the names of the backups in the store, oldest first, each once however many parts it has; anything else the store holds is not listed.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The backups' names</returns>
        Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Gets the number of parts a backup is kept in; 1 for a backup that is not split. A restore refuses a backup whose parts' manifests say it has another number of parts.
        /// </summary>
        /// <param name="name">The backup's name, one <see cref="ListAsync"/> lists</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The number of parts, 1 or more</returns>
        Task<int> GetPartCountAsync(string name, CancellationToken cancellationToken = default);

        /// <summary>
        /// Opens one part of a backup for reading, front to back.
        /// </summary>
        /// <param name="name">The backup's name, one <see cref="ListAsync"/> lists</param>
        /// <param name="part">The part, from 1 to <see cref="GetPartCountAsync"/></param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The part's tar bytes; the caller disposes of the stream</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="part"/> is below 1</exception>
        Task<Stream> OpenReadAsync(string name, int part, CancellationToken cancellationToken = default);

        /// <summary>
        /// Gets the SHA-256 stored with one part of a backup when it was put, lowercase hex.
        /// </summary>
        /// <param name="name">The backup's name, one <see cref="ListAsync"/> lists</param>
        /// <param name="part">The part, from 1 to <see cref="GetPartCountAsync"/></param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The part's SHA-256</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="part"/> is below 1</exception>
        Task<string> GetSha256Async(string name, int part, CancellationToken cancellationToken = default);

        /// <summary>
        /// Deletes a backup, every part of it. Once it starts, the backup is no longer listed, even if the delete fails part way.
        /// </summary>
        /// <param name="name">The backup's name</param>
        /// <param name="cancellationToken">Cancellation token</param>
        Task DeleteAsync(string name, CancellationToken cancellationToken = default);
    }
}
