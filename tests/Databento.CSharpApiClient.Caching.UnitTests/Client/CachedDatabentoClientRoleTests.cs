using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Json;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static Databento.CSharpApiClient.Caching.UnitTests.Client.CachedClientFixture;

namespace Databento.CSharpApiClient.Caching.UnitTests.Client
{
    /// <summary>
    /// A <see cref="CacheRole.Reader"/> serves what the cache holds and never downloads, writes or marks it, whichever way it is called; an
    /// owner holds <c>owner.lock</c> in the cache root while it lives, so a second owner of the root fails when it opens.
    /// </summary>
    [TestClass]
    public sealed class CachedDatabentoClientRoleTests
    {
        private static readonly string[] Symbols = { Call, Put };

        [TestMethod]
        public void Role_Default_IsOwner()
        {
            Assert.AreEqual(CacheRole.Owner, new CachedDatabentoClientOptions().Role);
        }

        [TestMethod]
        public void Constructor_RoleUndefined_Throws()
        {
            using(CachedClientFixture fixture = new())
            {
                ArgumentException ex = Assert.ThrowsException<ArgumentException>(() => fixture.CreateClient(options => options.Role = (CacheRole)7));

                StringAssert.Contains(ex.Message, "Role");
            }
        }

        [TestMethod]
        public async Task Reader_EveryDayCached_IsServedWithoutAskingDatabento()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient reader = CreateReader(fixture))
            {
                fixture.Cache.SaveDayFile(CacheFixture.Opra, CacheFixture.Cbbo, Call, Day, Cbbo(Call, Day, 1), Cbbo(Call, Day, 2));
                fixture.Cache.SaveDayFile(CacheFixture.Opra, CacheFixture.Cbbo, Put, Day, Cbbo(Put, Day, 3));
                RefuseEveryRequest(fixture);

                ICbboRecord[] served = await reader.GetCbbo1mAsync(Datasets.OpraPillar, Symbols, DayStart, DayEnd);

                Assert.AreEqual(3, served.Length);
            }
        }

        [TestMethod]
        [DataRow(CacheMode.Use, DisplayName = "Use, the default")]
        [DataRow(CacheMode.CacheOnly, DisplayName = "CacheOnly")]
        public async Task Reader_DayMissing_ThrowsNotCached_AndDownloadsNothing(CacheMode cacheMode)
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient reader = CreateReader(fixture))
            {
                fixture.Databento.Add(Schema.ConsolidatedBBO1Min, Cbbo(Call, Day, 1), Cbbo(Put, Day, 2));
                fixture.Cache.SaveDayFile(CacheFixture.Opra, CacheFixture.Cbbo, Call, Day, Cbbo(Call, Day, 1));

                NotCachedException ex = await Assert.ThrowsExceptionAsync<NotCachedException>(() => reader.GetCbbo1mAsync(Datasets.OpraPillar, Symbols, DayStart, DayEnd, cacheMode));

                Assert.AreEqual(1, ex.MissingDayCount);
                CollectionAssert.AreEqual(new[] { Day }, ex.MissingDays[Put].ToArray());
                Assert.AreEqual(0, fixture.Databento.TimeseriesRequests.Count);
                Assert.IsFalse(File.Exists(fixture.DayFilePath(Schema.ConsolidatedBBO1Min, Put, Day)), "nothing is saved");
            }
        }

        [TestMethod]
        public async Task Reader_ThroughTheClientsOwnInterface_DayMissing_ThrowsNotCached_AndDownloadsNothing()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient reader = CreateReader(fixture))
            {
                fixture.Databento.Add(Schema.ConsolidatedBBO1Min, Cbbo(Call, Day, 1), Cbbo(Put, Day, 2));
                IDatabentoTimeseriesClient timeseries = reader;

                await Assert.ThrowsExceptionAsync<NotCachedException>(() => timeseries.GetCbbo1mAsync(Datasets.OpraPillar, Symbols, DayStart, DayEnd));
                Assert.ThrowsException<NotCachedException>(() => timeseries.GetCbbo1m(Datasets.OpraPillar, Call, DayStart, DayEnd));

                Assert.AreEqual(0, fixture.Databento.TimeseriesRequests.Count);
            }
        }

        [TestMethod]
        public async Task Reader_ThroughTheClientsOwnInterface_EveryDayCached_IsServed()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient reader = CreateReader(fixture))
            {
                fixture.Cache.SaveDayFile(CacheFixture.Opra, CacheFixture.Cbbo, Call, Day, Cbbo(Call, Day, 1));
                RefuseEveryRequest(fixture);
                IDatabentoTimeseriesClient timeseries = reader;

                ICbboRecord[] served = await timeseries.GetCbbo1mAsync(Datasets.OpraPillar, new[] { Call }, DayStart, DayEnd);

                Assert.AreEqual(1, served.Length);
            }
        }

        [TestMethod]
        public async Task Reader_Bypass_Throws_AndAsksNothing()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient reader = CreateReader(fixture))
            {
                fixture.Cache.SaveDayFile(CacheFixture.Opra, CacheFixture.Cbbo, Call, Day, Cbbo(Call, Day, 1));
                RefuseEveryRequest(fixture);

                InvalidOperationException ex = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => reader.GetCbbo1mAsync(Datasets.OpraPillar, Call, DayStart, DayEnd, CacheMode.Bypass));

                StringAssert.Contains(ex.Message, "reader");
                StringAssert.Contains(ex.Message, "Bypass");
            }
        }

        [TestMethod]
        public async Task Reader_EnsureCachedAsync_Throws_AndAsksNothing()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient reader = CreateReader(fixture))
            {
                RefuseEveryRequest(fixture);

                InvalidOperationException ex = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => reader.EnsureCachedAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, Symbols, DayStart, DayEnd));

                StringAssert.Contains(ex.Message, "EnsureCachedAsync");
            }
        }

        [TestMethod]
        public async Task Reader_RunBatchJobAsync_Throws_AndAsksNothing()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient reader = CreateReader(fixture))
            {
                RefuseEveryRequest(fixture);

                InvalidOperationException ex = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => reader.RunBatchJobAsync(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, Symbols, DayStart, DayEnd, 10m));
                Assert.ThrowsException<InvalidOperationException>(() => reader.RunBatchJob(Datasets.OpraPillar, Schema.ConsolidatedBBO1Min, Symbols, DayStart, DayEnd, 10m));

                StringAssert.Contains(ex.Message, "RunBatchJobAsync");
            }
        }

        [TestMethod]
        public async Task Reader_IngestBatchFolderAsync_Throws_AndSavesNothing()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient reader = CreateReader(fixture))
            {
                string folder = Path.Combine(FakeDatabento.SamplesFolder, "A_dbn_zstd_day");

                InvalidOperationException ex = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => reader.IngestBatchFolderAsync(folder));
                Assert.ThrowsException<InvalidOperationException>(() => reader.IngestBatchFolder(folder));

                StringAssert.Contains(ex.Message, "IngestBatchFolderAsync");
                Assert.AreEqual(0, Directory.GetDirectories(fixture.Cache.Root).Length, "no day file is saved");
            }
        }

        [TestMethod]
        public async Task Reader_LeavesMetadataUnchanged()
        {
            using(CachedClientFixture fixture = new())
            {
                fixture.Cache.SaveDayFile(CacheFixture.Opra, CacheFixture.Cbbo, Call, Day, Cbbo(Call, Day, 1));
                string metadataPath = Path.Combine(fixture.Cache.Root, CacheMetadata.FileName);
                byte[] before = File.ReadAllBytes(metadataPath);
                DateTime writtenUtc = File.GetLastWriteTimeUtc(metadataPath);

                using(CachedDatabentoClient reader = CreateReader(fixture))
                {
                    await reader.GetCbbo1mAsync(Datasets.OpraPillar, Call, DayStart, DayEnd);
                    await Assert.ThrowsExceptionAsync<NotCachedException>(() => reader.GetCbbo1mAsync(Datasets.OpraPillar, Put, DayStart, DayEnd));
                }

                CollectionAssert.AreEqual(before, File.ReadAllBytes(metadataPath));
                Assert.AreEqual(writtenUtc, File.GetLastWriteTimeUtc(metadataPath));
            }
        }

        [TestMethod]
        public void Reader_VersionOneCache_IsRefused_AndLeftUnmarked()
        {
            using(CachedClientFixture fixture = new())
            {
                string metadataPath = Path.Combine(fixture.Cache.Root, CacheMetadata.FileName);
                File.WriteAllText(metadataPath, "{\n  \"format_version\": 1,\n  \"day_cutoff\": \"UTC\"\n}");
                byte[] before = File.ReadAllBytes(metadataPath);

                InvalidOperationException ex = Assert.ThrowsException<InvalidOperationException>(() => CreateReader(fixture));

                StringAssert.Contains(ex.Message, "owner");
                CollectionAssert.AreEqual(before, File.ReadAllBytes(metadataPath), "a reader never marks the cache");
            }
        }

        [TestMethod]
        public void Owner_VersionOneCache_IsMarked()
        {
            using(CachedClientFixture fixture = new())
            {
                string metadataPath = Path.Combine(fixture.Cache.Root, CacheMetadata.FileName);
                File.WriteAllText(metadataPath, "{\n  \"format_version\": 1,\n  \"day_cutoff\": \"UTC\"\n}");

                using(fixture.CreateClient())
                {
                }

                StringAssert.Contains(File.ReadAllText(metadataPath), "\"format_version\": 2");
            }
        }

        [TestMethod]
        public async Task Reader_UnparseableDayFile_IsKept()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient reader = CreateReader(fixture))
            {
                string path = fixture.Cache.SaveDayFile(CacheFixture.Opra, CacheFixture.Cbbo, Call, Day, Cbbo(Call, Day, 1));
                File.WriteAllBytes(path, new byte[] { 1, 2, 3 });

                await Assert.ThrowsExceptionAsync<NotCachedException>(() => reader.GetCbbo1mAsync(Datasets.OpraPillar, Call, DayStart, DayEnd));

                Assert.IsTrue(File.Exists(path), "the owner replaces it; a reader writes nothing");
            }
        }

        [TestMethod]
        [DataRow(false, DisplayName = "no Databento settings")]
        [DataRow(true, DisplayName = "no API key")]
        public async Task Reader_WithoutAnApiKey_ReadsTheCache(bool settingsWithoutKey)
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient reader = fixture.CreateClient(options =>
            {
                options.Role = CacheRole.Reader;
                options.Databento = settingsWithoutKey ? new DatabentoOptions() : null;
            }))
            {
                fixture.Cache.SaveDayFile(CacheFixture.Opra, CacheFixture.Cbbo, Call, Day, Cbbo(Call, Day, 1));

                ICbboRecord[] served = await reader.GetCbbo1mAsync(Datasets.OpraPillar, Call, DayStart, DayEnd);
                await Assert.ThrowsExceptionAsync<NotCachedException>(() => reader.GetCbbo1mAsync(Datasets.OpraPillar, Put, DayStart, DayEnd));

                Assert.AreEqual(1, served.Length);
            }
        }

        [TestMethod]
        public async Task Reader_WithoutAnApiKey_MetadataCall_Throws()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient reader = fixture.CreateClient(options =>
            {
                options.Role = CacheRole.Reader;
                options.Databento = null;
            }))
            {
                InvalidOperationException ex = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => reader.ListDatasetsAsync());

                StringAssert.Contains(ex.Message, "API key");
                Assert.AreEqual(0, fixture.Databento.RequestsTo("metadata.list_datasets").Count);
            }
        }

        [TestMethod]
        public void Reader_WithAnApiKey_MetadataCall_IsPassedThrough()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient reader = CreateReader(fixture))
            {
                double cost = ((ICachedDatabentoClient)reader).GetCost(Datasets.OpraPillar, new[] { Call }, Schema.ConsolidatedBBO1Min, DayStart, DayEnd);

                Assert.AreEqual(1, fixture.Databento.RequestsTo("metadata.get_cost").Count);
                Assert.IsTrue(cost > 0);
            }
        }

        [TestMethod]
        public void Owner_WithoutAnApiKey_Throws()
        {
            using(CachedClientFixture fixture = new())
            {
                Assert.ThrowsException<ArgumentException>(() => fixture.CreateClient(options => options.Databento = null));
                Assert.ThrowsException<ArgumentException>(() => fixture.CreateClient(options => options.Databento = new DatabentoOptions()));

                // the second one failed once it held the lock, and let it go
                using(fixture.CreateClient())
                {
                }
            }
        }

        [TestMethod]
        public void Owner_RestoreInProgress_IsRefused_AndLetsTheLockGo()
        {
            using(CachedClientFixture fixture = new())
            {
                string marker = Path.Combine(fixture.Cache.Root, CacheRestoreMarker.FileName);
                File.WriteAllText(marker, "backup 20261119T021530");

                Assert.ThrowsException<InvalidOperationException>(() => fixture.CreateClient());

                Assert.IsFalse(CacheOwnerLock.IsHeld(fixture.Cache.Root));
                File.Delete(marker);
                using(fixture.CreateClient())
                {
                    Assert.IsTrue(CacheOwnerLock.IsHeld(fixture.Cache.Root));
                }
            }
        }

        [TestMethod]
        public void SecondOwner_SameRoot_FailsWhenItOpens_AndOpensOnceTheFirstIsDisposed()
        {
            using(CachedClientFixture fixture = new())
            {
                CachedDatabentoClient first = fixture.CreateClient();
                try
                {
                    InvalidOperationException ex = Assert.ThrowsException<InvalidOperationException>(() => fixture.CreateClient());

                    StringAssert.Contains(ex.Message, CacheOwnerLock.FileName);
                    Assert.IsTrue(File.Exists(Path.Combine(fixture.Cache.Root, CacheOwnerLock.FileName)));
                }
                finally
                {
                    first.Dispose();
                }

                Assert.IsFalse(File.Exists(Path.Combine(fixture.Cache.Root, CacheOwnerLock.FileName)), "the lock goes with its owner");
                using(fixture.CreateClient())
                {
                }
            }
        }

        [TestMethod]
        public void Owner_RootNotThereYet_CreatesItForItsLock()
        {
            using(CachedClientFixture fixture = new())
            using(fixture.CreateClient(options => options.CacheRoot = Path.Combine(fixture.Cache.Folder, "New")))
            {
                Assert.IsTrue(File.Exists(Path.Combine(fixture.Cache.Folder, "New", CacheOwnerLock.FileName)));
            }
        }

        [TestMethod]
        public void SecondOwner_FailingOnce_FailsAgain_AsTheFirstStillHoldsTheRoot()
        {
            using(CachedClientFixture fixture = new())
            using(fixture.CreateClient())
            {
                Assert.ThrowsException<InvalidOperationException>(() => fixture.CreateClient());
                Assert.ThrowsException<InvalidOperationException>(() => fixture.CreateClient());
            }
        }

        [TestMethod]
        public async Task Readers_BesideTheOwner_TakeNoLock()
        {
            using(CachedClientFixture fixture = new())
            using(CachedDatabentoClient owner = fixture.CreateClient())
            using(CachedDatabentoClient reader = CreateReader(fixture))
            using(CachedDatabentoClient secondReader = CreateReader(fixture))
            {
                fixture.Databento.Add(Schema.ConsolidatedBBO1Min, Cbbo(Call, Day, 1));

                await owner.GetCbbo1mAsync(Datasets.OpraPillar, Call, DayStart, DayEnd);
                ICbboRecord[] read = await reader.GetCbbo1mAsync(Datasets.OpraPillar, Call, DayStart, DayEnd);
                ICbboRecord[] readAgain = await secondReader.GetCbbo1mAsync(Datasets.OpraPillar, Call, DayStart, DayEnd);

                Assert.AreEqual(1, read.Length);
                Assert.AreEqual(1, readAgain.Length);
                Assert.AreEqual(1, fixture.Databento.TimeseriesRequests.Count, "the owner's download only");
            }
        }

        [TestMethod]
        public void Reader_RootNotThere_OpensWithoutCreatingIt()
        {
            using(CachedClientFixture fixture = new())
            {
                string root = Path.Combine(fixture.Cache.Folder, "None");

                using(fixture.CreateClient(options =>
                {
                    options.Role = CacheRole.Reader;
                    options.CacheRoot = root;
                }))
                {
                }

                Assert.IsFalse(Directory.Exists(root));
            }
        }

        private static CachedDatabentoClient CreateReader(CachedClientFixture fixture)
        {
            return fixture.CreateClient(options => options.Role = CacheRole.Reader);
        }

        private static void RefuseEveryRequest(CachedClientFixture fixture)
        {
            fixture.Databento.Respond = request => throw new HttpRequestException("A reader asked Databento: " + request.Path);
        }
    }
}
