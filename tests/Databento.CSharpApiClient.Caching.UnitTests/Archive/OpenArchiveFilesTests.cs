using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests.Archive
{
    /// <summary>
    /// The pool holds one open file per path, shared by every read of it. It holds a reference of its own and each read one more, and a file closes once the count reaches 0,
    /// so a file the pool drops while a read uses it closes only when that read is done.
    /// </summary>
    [TestClass]
    public sealed class OpenArchiveFilesTests
    {
        private const string MonthPath = "month.dbnpack";

        private const string OtherMonthPath = "other.dbnpack";

        private FakeTimeProvider clock;

        private OpenArchiveFiles openFiles;

        private List<FakeOpenFile> opened;

        [TestInitialize]
        public void Initialize()
        {
            this.clock = new FakeTimeProvider(new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc));
            this.openFiles = new OpenArchiveFiles(this.clock);
            this.opened = new List<FakeOpenFile>();
        }

        [TestCleanup]
        public void Cleanup()
        {
            this.openFiles.Dispose();
        }

        [TestMethod]
        public async Task RentAsync_FileHeld_IsSharedByEveryRead()
        {
            OpenArchiveFile first = await this.RentAsync(MonthPath);
            OpenArchiveFile second = await this.RentAsync(MonthPath);

            Assert.AreSame(first, second);
            Assert.AreEqual(1, this.opened.Count);
            await first.ReturnAsync();
            await second.ReturnAsync();
            Assert.IsFalse(this.opened[0].IsClosed, "held for the next read");
            Assert.AreEqual(1, this.openFiles.OpenFileCount);
        }

        [TestMethod]
        public void MarkUsed_SequenceNotAboveTheLast_Throws()
        {
            OpenArchiveFile file = new(MonthPath, new FakeOpenFile(), () => { });
            file.StartIdleCheck();

            file.MarkUsed(5);

            Assert.AreEqual(5, file.LastUseSequence);
            Assert.IsTrue(file.IsUsedSinceIdleCheck);
            file.StartIdleCheck();
            Assert.ThrowsException<ArgumentOutOfRangeException>(() => file.MarkUsed(5));
            Assert.ThrowsException<ArgumentOutOfRangeException>(() => file.MarkUsed(4));
            Assert.AreEqual(5, file.LastUseSequence, "a refused sequence changes nothing");
            Assert.IsFalse(file.IsUsedSinceIdleCheck);
        }

        [TestMethod]
        public async Task DropAsync_FileARentHolds_ClosesItOnceTheReadReturnsIt()
        {
            OpenArchiveFile rented = await this.RentAsync(MonthPath);

            await this.openFiles.DropAsync(MonthPath);

            Assert.IsFalse(this.opened[0].IsClosed, "the read under way keeps it open");
            await rented.ReturnAsync();
            Assert.IsTrue(this.opened[0].IsClosed);
            Assert.AreEqual(0, this.openFiles.OpenFileCount);
        }

        [TestMethod]
        public async Task RentAsync_FileDropped_OpensANewOneRatherThanTheClosedOne()
        {
            OpenArchiveFile dropped = await this.RentAsync(MonthPath);
            await dropped.ReturnAsync();
            await this.openFiles.DropAsync(MonthPath);

            OpenArchiveFile rented = await this.RentAsync(MonthPath);

            Assert.AreNotSame(dropped, rented);
            Assert.AreEqual(2, this.opened.Count);
            Assert.IsTrue(this.opened[0].IsClosed);
            Assert.IsFalse(this.opened[1].IsClosed);
            Assert.IsFalse(dropped.TryRent(), "a file whose count reached 0 is never rented again");
            await rented.ReturnAsync();
        }

        [TestMethod]
        public async Task DropAsync_RentOfAFileAlreadyReplaced_LeavesTheReplacementOpen()
        {
            OpenArchiveFile replaced = await this.RentAsync(MonthPath);
            await this.openFiles.DropAsync(MonthPath);
            OpenArchiveFile replacement = await this.RentAsync(MonthPath);

            await this.openFiles.DropAsync(replaced);
            await replaced.ReturnAsync();

            Assert.IsTrue(this.opened[0].IsClosed);
            Assert.IsFalse(this.opened[1].IsClosed);
            Assert.AreSame(replacement, await this.RentAsync(MonthPath));
        }

        [TestMethod]
        public async Task DropAsync_RentOfAFileAlreadyEvicted_KeepsItOpenUntilTheReadReturnsIt()
        {
            this.UsePool(maxOpenFiles: 1);
            OpenArchiveFile evicted = await this.RentAsync(MonthPath);
            await (await this.RentAsync(OtherMonthPath)).ReturnAsync();

            await this.openFiles.DropAsync(evicted);

            Assert.IsFalse(this.opened[0].IsClosed, "the eviction gave back the pool's reference; the drop has none left to give");
            await evicted.ReturnAsync();
            Assert.IsTrue(this.opened[0].IsClosed);
            Assert.IsFalse(this.opened[1].IsClosed);
        }

        [TestMethod]
        public async Task HoldAsync_FileOpenedElsewhere_IsRentedWithoutOpeningAgain()
        {
            FakeOpenFile file = new();

            await this.openFiles.HoldAsync(MonthPath, file);
            OpenArchiveFile rented = await this.RentAsync(MonthPath);

            Assert.AreSame(file, rented.Resource);
            Assert.AreEqual(0, this.opened.Count);
            await rented.ReturnAsync();
        }

        [TestMethod]
        public async Task RentAsync_MoreFilesThanTheCap_ClosesTheLeastRecentlyUsed()
        {
            this.UsePool(maxOpenFiles: 2);
            await (await this.RentAsync(MonthPath)).ReturnAsync();
            await (await this.RentAsync(OtherMonthPath)).ReturnAsync();
            await (await this.RentAsync(MonthPath)).ReturnAsync();

            await (await this.RentAsync("third.dbnpack")).ReturnAsync();

            Assert.AreEqual(2, this.openFiles.OpenFileCount);
            Assert.IsFalse(this.opened[0].IsClosed, "used after the other");
            Assert.IsTrue(this.opened[1].IsClosed, "used longest ago");
        }

        [TestMethod]
        public async Task RentAsync_MoreFilesThanTheCapAllInUse_ClosesTheOldestOnceItsReadReturnsIt()
        {
            this.UsePool(maxOpenFiles: 1);
            OpenArchiveFile first = await this.RentAsync(MonthPath);

            OpenArchiveFile second = await this.RentAsync(OtherMonthPath);

            Assert.IsFalse(this.opened[0].IsClosed, "its read is under way");
            await first.ReturnAsync();
            Assert.IsTrue(this.opened[0].IsClosed);
            await second.ReturnAsync();
            Assert.AreEqual(1, this.openFiles.OpenFileCount);
        }

        [TestMethod]
        public async Task RentAsync_FilesKeepingMoreThanTheMemoryCap_ClosesTheLeastRecentlyUsed()
        {
            // a Parquet reader keeps its footer and last row group; a DbnPack handle keeps nothing, so any number fit
            this.openFiles.Dispose();
            this.openFiles = new OpenArchiveFiles(this.clock, maxHeldMemoryBytes: 250);
            await (await this.RentAsync(MonthPath, 100)).ReturnAsync();
            await (await this.RentAsync(OtherMonthPath, 100)).ReturnAsync();
            await (await this.RentAsync("handle.dbnpack", 0)).ReturnAsync();

            await (await this.RentAsync("third.parquet", 100)).ReturnAsync();

            Assert.AreEqual(3, this.openFiles.OpenFileCount);
            Assert.IsTrue(this.opened[0].IsClosed, "used longest ago");
            Assert.IsFalse(this.opened[1].IsClosed);
            Assert.IsFalse(this.opened[2].IsClosed);
        }

        [TestMethod]
        public async Task RentAsync_OneFileKeepingMoreThanTheMemoryCap_IsKeptUntilAnotherIsOpened()
        {
            this.openFiles.Dispose();
            this.openFiles = new OpenArchiveFiles(this.clock, maxHeldMemoryBytes: 50);

            await (await this.RentAsync(MonthPath, 100)).ReturnAsync();
            Assert.IsFalse(this.opened[0].IsClosed, "the file held last stays, whatever it keeps");

            await (await this.RentAsync(OtherMonthPath, 100)).ReturnAsync();
            Assert.IsTrue(this.opened[0].IsClosed);
            Assert.AreEqual(1, this.openFiles.OpenFileCount);
        }

        [TestMethod]
        public async Task IdleCloseTimer_FileUnusedSinceTheLastTick_IsClosed()
        {
            await (await this.RentAsync(MonthPath)).ReturnAsync();
            await (await this.RentAsync(OtherMonthPath)).ReturnAsync();

            this.clock.FirePeriodicTimers();
            Assert.AreEqual(2, this.openFiles.OpenFileCount, "both were used since the pool started");

            await (await this.RentAsync(MonthPath)).ReturnAsync();
            this.clock.FirePeriodicTimers();

            Assert.IsFalse(this.opened[0].IsClosed, "used since the last tick");
            Assert.IsTrue(this.opened[1].IsClosed, "unused for a whole interval");
            Assert.AreEqual(1, this.openFiles.OpenFileCount);
        }

        [TestMethod]
        public async Task IdleCloseTimer_FileARentHolds_ClosesItOnceTheReadReturnsIt()
        {
            OpenArchiveFile rented = await this.RentAsync(MonthPath);
            this.clock.FirePeriodicTimers();

            this.clock.FirePeriodicTimers();

            Assert.IsFalse(this.opened[0].IsClosed);
            await rented.ReturnAsync();
            Assert.IsTrue(this.opened[0].IsClosed);
        }

        [TestMethod]
        public async Task Dispose_FileARentHolds_ClosesItOnReturnAndRefusesRents()
        {
            OpenArchiveFile rented = await this.RentAsync(MonthPath);

            this.openFiles.Dispose();

            Assert.IsFalse(this.opened[0].IsClosed);
            await rented.ReturnAsync();
            Assert.IsTrue(this.opened[0].IsClosed);
            await Assert.ThrowsExceptionAsync<ObjectDisposedException>(() => this.RentAsync(OtherMonthPath));
        }

        [TestMethod]
        public async Task RentAsync_ManyReadsWhileTheFileIsDropped_ServesEachFromAnOpenFile()
        {
            int closedWhileRented = 0;
            Task[] reads = new Task[8];
            for(int reader = 0; reader < reads.Length; ++reader)
            {
                reads[reader] = Task.Run(async () =>
                {
                    for(int i = 0; i < 500; ++i)
                    {
                        OpenArchiveFile rented = await this.RentAsync(MonthPath);
                        if(((FakeOpenFile)rented.Resource).IsClosed)
                        {
                            Interlocked.Increment(ref closedWhileRented);
                        }

                        await rented.ReturnAsync();
                    }
                });
            }

            for(int i = 0; i < 500; ++i)
            {
                await this.openFiles.DropAsync(MonthPath);
            }

            await Task.WhenAll(reads);
            Assert.AreEqual(0, closedWhileRented);
        }

        private Task<OpenArchiveFile> RentAsync(string path, long estimatedMemoryBytes = 0)
        {
            return this.openFiles.RentAsync(path, () =>
            {
                FakeOpenFile file = new(estimatedMemoryBytes);
                lock(this.opened)
                {
                    this.opened.Add(file);
                }

                return Task.FromResult<IArchiveFileResource>(file);
            });
        }

        private void UsePool(int maxOpenFiles)
        {
            this.openFiles.Dispose();
            this.openFiles = new OpenArchiveFiles(this.clock, maxOpenFiles);
        }

        /// <summary>
        /// An open file that keeps the memory it is given and notes when it is closed
        /// </summary>
        private sealed class FakeOpenFile : IArchiveFileResource
        {
            private int closed;

            public FakeOpenFile(long estimatedMemoryBytes = 0)
            {
                this.EstimatedMemoryBytes = estimatedMemoryBytes;
            }

            public long EstimatedMemoryBytes { get; }

            public bool IsClosed => Volatile.Read(ref this.closed) == 1;

            public ValueTask DisposeAsync()
            {
                if(Interlocked.Exchange(ref this.closed, 1) == 1)
                {
                    throw new InvalidOperationException("closed twice");
                }

                return ValueTask.CompletedTask;
            }
        }
    }
}
