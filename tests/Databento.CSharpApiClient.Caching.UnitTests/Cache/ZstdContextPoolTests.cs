using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Cache;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests.Cache
{
    /// <summary>
    /// The pool never makes a caller wait, but keeps no more contexts than its cap: a burst of parallel calls creates what it needs, and
    /// every context beyond the cap is disposed when it comes back
    /// </summary>
    [TestClass]
    public class ZstdContextPoolTests
    {
        [TestMethod]
        public void Rent_EmptyPool_CreatesAContext()
        {
            ZstdContextPool<FakeZstdContext> pool = new(() => new FakeZstdContext(), maxPooledCount: 2);

            FakeZstdContext rentedContext = pool.Rent();

            Assert.IsNotNull(rentedContext);
            Assert.AreEqual(0, pool.PooledCount);
        }

        [TestMethod]
        public void Rent_AfterAReturn_ReusesTheReturnedContext()
        {
            int createdCount = 0;
            ZstdContextPool<FakeZstdContext> pool = new(() =>
            {
                ++createdCount;
                return new FakeZstdContext();
            }, maxPooledCount: 2);
            FakeZstdContext firstContext = pool.Rent();
            pool.Return(firstContext);

            FakeZstdContext secondContext = pool.Rent();

            Assert.AreSame(firstContext, secondContext);
            Assert.AreEqual(1, createdCount);
            Assert.IsFalse(secondContext.IsDisposed);
        }

        [TestMethod]
        public void Return_BurstBeyondTheCap_KeepsTheCapAndDisposesTheRest()
        {
            // a burst of five at once: five contexts are created, two are kept, three are freed
            ZstdContextPool<FakeZstdContext> pool = new(() => new FakeZstdContext(), maxPooledCount: 2);
            FakeZstdContext[] rentedContexts = Enumerable.Range(0, 5).Select(_ => pool.Rent()).ToArray();

            foreach(FakeZstdContext rentedContext in rentedContexts)
            {
                pool.Return(rentedContext);
            }

            Assert.AreEqual(2, pool.PooledCount);
            Assert.AreEqual(3, rentedContexts.Count(rentedContext => rentedContext.IsDisposed));
            Assert.IsTrue(rentedContexts.Take(2).All(rentedContext => !rentedContext.IsDisposed), "the first returned are the ones kept");
        }

        [TestMethod]
        public async Task RentAndReturn_ManyParallelCallers_NeverKeepMoreThanTheCap()
        {
            ZstdContextPool<FakeZstdContext> pool = new(() => new FakeZstdContext(), maxPooledCount: 4);
            List<FakeZstdContext> createdContexts = new();

            await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => Task.Run(() =>
            {
                FakeZstdContext rentedContext = pool.Rent();
                lock(createdContexts)
                {
                    if(!createdContexts.Contains(rentedContext))
                    {
                        createdContexts.Add(rentedContext);
                    }
                }

                pool.Return(rentedContext);
            })));

            Assert.IsTrue(pool.PooledCount <= 4);
            Assert.AreEqual(pool.PooledCount, createdContexts.Count(createdContext => !createdContext.IsDisposed), "every context not kept is disposed");
        }

        [TestMethod]
        public void Constructor_CapBelowOne_Throws()
        {
            Assert.ThrowsException<ArgumentOutOfRangeException>(() => new ZstdContextPool<FakeZstdContext>(() => new FakeZstdContext(), maxPooledCount: 0));
        }

        private sealed class FakeZstdContext : IDisposable
        {
            public bool IsDisposed { get; private set; }

            public void Dispose()
            {
                this.IsDisposed = true;
            }
        }
    }
}
