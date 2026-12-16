using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Databento.CSharpApiClient.Caching.UnitTests
{
    /// <summary>
    /// A store of one tar: it implements only the one-tar calls, over a local store, so the part calls run their default implementations
    /// </summary>
    internal sealed class FakeOneTarBackupStore : IBackupStore
    {
        private readonly IBackupStore inner;

        public FakeOneTarBackupStore(IBackupStore inner)
        {
            this.inner = inner;
        }

        public string Location => this.inner.Location;

        public Task PutAsync(string name, string tarPath, string sha256, CancellationToken cancellationToken = default)
        {
            return this.inner.PutAsync(name, tarPath, sha256, cancellationToken);
        }

        public Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default)
        {
            return this.inner.ListAsync(cancellationToken);
        }

        public Task<Stream> OpenReadAsync(string name, CancellationToken cancellationToken = default)
        {
            return this.inner.OpenReadAsync(name, cancellationToken);
        }

        public Task<string> GetSha256Async(string name, CancellationToken cancellationToken = default)
        {
            return this.inner.GetSha256Async(name, cancellationToken);
        }

        public Task DeleteAsync(string name, CancellationToken cancellationToken = default)
        {
            return this.inner.DeleteAsync(name, cancellationToken);
        }
    }
}
