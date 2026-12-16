using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Databento.CSharpApiClient.Caching.UnitTests
{
    /// <summary>
    /// A store written before backups had parts: it implements only the one-tar calls, over a local store, so the part calls run their default implementations
    /// </summary>
    internal sealed class FakeOneTarBackupStore : IBackupStore
    {
        private readonly IBackupStore inner;

        public FakeOneTarBackupStore(IBackupStore inner)
        {
            this.inner = inner;
        }

        public string Location => this.inner.Location;

#pragma warning disable CS0618 // the one-tar calls are all this store implements
        [Obsolete("The one-tar call, kept until 3.0.0")]
        public Task PutAsync(string name, string tarPath, string sha256, CancellationToken cancellationToken = default)
        {
            return this.inner.PutAsync(name, tarPath, sha256, cancellationToken);
        }

        public Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default)
        {
            return this.inner.ListAsync(cancellationToken);
        }

        [Obsolete("The one-tar call, kept until 3.0.0")]
        public Task<Stream> OpenReadAsync(string name, CancellationToken cancellationToken = default)
        {
            return this.inner.OpenReadAsync(name, cancellationToken);
        }

        [Obsolete("The one-tar call, kept until 3.0.0")]
        public Task<string> GetSha256Async(string name, CancellationToken cancellationToken = default)
        {
            return this.inner.GetSha256Async(name, cancellationToken);
        }
#pragma warning restore CS0618

        public Task DeleteAsync(string name, CancellationToken cancellationToken = default)
        {
            return this.inner.DeleteAsync(name, cancellationToken);
        }
    }
}
