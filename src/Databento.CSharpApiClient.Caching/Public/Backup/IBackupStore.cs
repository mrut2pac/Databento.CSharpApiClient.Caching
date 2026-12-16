using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// Keeps the backups of a cache under each backup's name (its start, UTC, <c>yyyyMMddTHHmmss</c>): one tar each, or several parts numbered from 1 when
    /// <see cref="CacheBackupOptions.MaxTarBytes"/> splits it, every tar with its SHA-256. A backup is in the store whole or not at all: a reader never sees one half put or half deleted.
    /// </summary>
    /// <remarks>
    /// A store written for versions before 2.3 implements the calls without a part number, which are obsolete and go in 3.0.0. The part calls' default implementations serve such a store
    /// for a backup of one part, and its put of several parts throws <see cref="NotSupportedException"/>; a store implements the part calls to keep split backups.
    /// Those defaults call the calls without a part, so a store whose calls without a part forward to the part calls must implement every part call, or the two call each other without end.
    /// </remarks>
    public interface IBackupStore
    {
        /// <summary>
        /// Gets where the store keeps its backups, for messages and reports.
        /// </summary>
        string Location { get; }

        /// <summary>
        /// Puts a finished backup of one tar into the store; on return it is there whole, and on a failure nothing of it is.
        /// </summary>
        /// <param name="name">The backup's name; one the store already holds is refused</param>
        /// <param name="tarPath">The finished, checked tar in the staging folder; the store may move it, so it may be gone from there on return</param>
        /// <param name="sha256">The tar's SHA-256, lowercase hex</param>
        /// <param name="cancellationToken">Cancellation token</param>
        [Obsolete("Use PutAsync(name, parts, cancellationToken). PutAsync(name, tarPath, sha256, cancellationToken) is removed in 3.0.0.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        Task PutAsync(string name, string tarPath, string sha256, CancellationToken cancellationToken = default);

        /// <summary>
        /// Puts a finished backup into the store, its parts in order; on return it is there whole, every part, and on a failure nothing of it is.
        /// </summary>
        /// <param name="name">The backup's name; one the store already holds is refused</param>
        /// <param name="parts">The backup's tars, part 1 first; one part for a backup that is not split</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <exception cref="NotSupportedException">The store keeps a backup as one tar only, and it is given several parts</exception>
        Task PutAsync(string name, IReadOnlyList<BackupPart> parts, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(parts);
            if(parts.Count != 1)
            {
                throw new NotSupportedException(
                    Invariant($"{this.GetType().Name} keeps a backup as one tar only, so it cannot keep {name} in {parts.Count} parts: back up without MaxTarBytes, or into a store that splits."));
            }

#pragma warning disable CS0618 // the one-tar call is what a store written before parts implements
            return this.PutAsync(name, parts[0].TarPath, parts[0].Sha256, cancellationToken);
#pragma warning restore CS0618
        }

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
        Task<int> GetPartCountAsync(string name, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(1);
        }

        /// <summary>
        /// Opens a backup's tar for reading, front to back.
        /// </summary>
        /// <param name="name">The backup's name, one <see cref="ListAsync"/> lists</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The tar's bytes; the caller disposes of the stream</returns>
        [Obsolete("Use OpenReadAsync(name, part, cancellationToken). OpenReadAsync(name, cancellationToken) is removed in 3.0.0.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        Task<Stream> OpenReadAsync(string name, CancellationToken cancellationToken = default);

        /// <summary>
        /// Opens one part of a backup for reading, front to back.
        /// </summary>
        /// <param name="name">The backup's name, one <see cref="ListAsync"/> lists</param>
        /// <param name="part">The part, from 1 to <see cref="GetPartCountAsync"/></param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The part's tar bytes; the caller disposes of the stream</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="part"/> is below 1, or past the one part a store of one tar keeps</exception>
        Task<Stream> OpenReadAsync(string name, int part, CancellationToken cancellationToken = default)
        {
            ThrowIfNotTheOnlyPart(part);
#pragma warning disable CS0618 // the one-tar call is what a store written before parts implements
            return this.OpenReadAsync(name, cancellationToken);
#pragma warning restore CS0618
        }

        /// <summary>
        /// Gets the SHA-256 stored with a backup's tar when it was put, lowercase hex.
        /// </summary>
        /// <param name="name">The backup's name, one <see cref="ListAsync"/> lists</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The tar's SHA-256</returns>
        [Obsolete("Use GetSha256Async(name, part, cancellationToken). GetSha256Async(name, cancellationToken) is removed in 3.0.0.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        Task<string> GetSha256Async(string name, CancellationToken cancellationToken = default);

        /// <summary>
        /// Gets the SHA-256 stored with one part of a backup when it was put, lowercase hex.
        /// </summary>
        /// <param name="name">The backup's name, one <see cref="ListAsync"/> lists</param>
        /// <param name="part">The part, from 1 to <see cref="GetPartCountAsync"/></param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>The part's SHA-256</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="part"/> is below 1, or past the one part a store of one tar keeps</exception>
        Task<string> GetSha256Async(string name, int part, CancellationToken cancellationToken = default)
        {
            ThrowIfNotTheOnlyPart(part);
#pragma warning disable CS0618 // the one-tar call is what a store written before parts implements
            return this.GetSha256Async(name, cancellationToken);
#pragma warning restore CS0618
        }

        /// <summary>
        /// Deletes a backup, every part of it. Once it starts, the backup is no longer listed, even if the delete fails part way.
        /// </summary>
        /// <param name="name">The backup's name</param>
        /// <param name="cancellationToken">Cancellation token</param>
        Task DeleteAsync(string name, CancellationToken cancellationToken = default);

        private static void ThrowIfNotTheOnlyPart(int part)
        {
            if(part != 1)
            {
                throw new ArgumentOutOfRangeException(nameof(part), part, "The store keeps a backup as one tar, part 1.");
            }
        }
    }
}
