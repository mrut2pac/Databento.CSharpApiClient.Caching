using System;
using System.IO;

using Databento.CSharpApiClient.Caching.Tool;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests.Tool
{
    [TestClass]
    public sealed class CacheRootFinderTests
    {
        private CacheFixture cache;

        [TestInitialize]
        public void Initialize()
        {
            this.cache = new CacheFixture();
        }

        [TestCleanup]
        public void Cleanup()
        {
            this.cache.Dispose();
        }

        [TestMethod]
        public void Find_RootGiven_IsUsed_ResolvedFromTheCurrentFolder()
        {
            Assert.AreEqual(Path.Combine(this.cache.Folder, "Given"), CacheRootFinder.Find("Given", this.cache.Root, this.cache.Folder));
        }

        [TestMethod]
        public void Find_NoneGiven_TheEnvironmentsIsUsed()
        {
            Assert.AreEqual(Path.Combine(this.cache.Folder, "FromEnvironment"), CacheRootFinder.Find(null, "FromEnvironment", this.cache.Folder));
        }

        [TestMethod]
        public void Find_RunInsideACache_FindsTheRootAbove()
        {
            Directory.CreateDirectory(this.cache.CbboDirectory);

            Assert.AreEqual(this.cache.Root, CacheRootFinder.Find(null, null, this.cache.CbboDirectory));
            Assert.AreEqual(this.cache.Root, CacheRootFinder.Find(" ", string.Empty, this.cache.Root));
        }

        [TestMethod]
        public void Find_NoCacheAboveAndNoneGiven_IsNull()
        {
            string outside = Path.Combine(Path.GetTempPath(), "CachingUnitTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(outside);
            try
            {
                Assert.IsNull(CacheRootFinder.Find(null, null, outside));
            }
            finally
            {
                Directory.Delete(outside);
            }
        }
    }
}
