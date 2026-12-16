using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests
{
    /// <summary>
    /// The local store: a backup put whole beside its hash, or as numbered parts each beside its hash, listed once and oldest first, read back and deleted with every part,
    /// and nothing else of its folder touched
    /// </summary>
    [TestClass]
    public class LocalDirectoryBackupStoreTests
    {
        private const string Name = "20261119T021530";

        private string folder;

        private string StoreFolder => Path.Combine(this.folder, "Backups");

        private string StagingFolder => Path.Combine(this.folder, "Staging");

        [TestInitialize]
        public void TestInitialize()
        {
            this.folder = Path.Combine(Path.GetTempPath(), "LocalDirectoryBackupStoreTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(this.StagingFolder);
        }

        [TestCleanup]
        public void TestCleanup()
        {
            if(Directory.Exists(this.folder))
            {
                Directory.Delete(this.folder, recursive: true);
            }
        }

        [TestMethod]
        public async Task Put_FinishedTar_IsMovedInBesideItsHashAndReadsBack()
        {
            LocalDirectoryBackupStore store = this.CreateStore();
            string tarPath = this.WriteStagedTar(1, 2, 3);

            await store.PutAsync(Name, new[] { new BackupPart(tarPath, "abc123") });

            Assert.IsFalse(File.Exists(tarPath), "moved, not copied");
            CollectionAssert.AreEquivalent(new[] { Name + ".tar", Name + ".tar.sha256" }, this.StoreFiles(), "no partial file left");
            CollectionAssert.AreEqual(new[] { Name }, (await store.ListAsync()).ToArray());
            Assert.AreEqual(1, await store.GetPartCountAsync(Name));
            Assert.AreEqual("abc123", await store.GetSha256Async(Name, 1));
            Assert.AreEqual("abc123  " + Name + ".tar\n", File.ReadAllText(Path.Combine(this.StoreFolder, Name + ".tar.sha256")), "as sha256sum writes it");
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, await ReadPartAsync(store, 1));
            Assert.AreEqual(this.StoreFolder, store.Location);
        }

        [TestMethod]
        public async Task Put_SeveralParts_AreNumberedTarsEachBesideItsHash_ListedOnce()
        {
            LocalDirectoryBackupStore store = this.CreateStore();

            await store.PutAsync(Name, new[]
            {
                new BackupPart(this.WriteStagedTar(1), "aa"),
                new BackupPart(this.WriteStagedTar(2, 2), "bb"),
                new BackupPart(this.WriteStagedTar(3, 3, 3), "cc"),
            });

            CollectionAssert.AreEquivalent(
                new[]
                {
                    Name + ".part001of003.tar", Name + ".part001of003.tar.sha256", Name + ".part002of003.tar", Name + ".part002of003.tar.sha256", Name + ".part003of003.tar",
                    Name + ".part003of003.tar.sha256",
                },
                this.StoreFiles(),
                "no partial file left, and no tar of one part");
            CollectionAssert.AreEqual(new[] { Name }, (await store.ListAsync()).ToArray());
            Assert.AreEqual(3, await store.GetPartCountAsync(Name));
            Assert.AreEqual("bb", await store.GetSha256Async(Name, 2));
            Assert.AreEqual("bb  " + Name + ".part002of003.tar\n", File.ReadAllText(Path.Combine(this.StoreFolder, Name + ".part002of003.tar.sha256")), "sha256sum -c checks each part");
            CollectionAssert.AreEqual(new byte[] { 3, 3, 3 }, await ReadPartAsync(store, 3));
        }

        [TestMethod]
        public async Task Put_LaterPartThatCannotBeMoved_LeavesNothingInTheStore()
        {
            LocalDirectoryBackupStore store = this.CreateStore();
            BackupPart[] parts = { new(this.WriteStagedTar(1), "aa"), new(Path.Combine(this.StagingFolder, "missing.tar"), "bb") };

            await Assert.ThrowsExceptionAsync<FileNotFoundException>(() => store.PutAsync(Name, parts));

            Assert.AreEqual(0, this.StoreFiles().Length);
        }

        [TestMethod]
        public async Task Put_NameAlreadyInTheStore_ThrowsAndLeavesTheOldOne()
        {
            LocalDirectoryBackupStore store = this.CreateStore();
            await store.PutAsync(Name, new[] { new BackupPart(this.WriteStagedTar(1), "old") });

            await Assert.ThrowsExceptionAsync<IOException>(() => store.PutAsync(Name, new[] { new BackupPart(this.WriteStagedTar(2), "new") }));
            await Assert.ThrowsExceptionAsync<IOException>(() => store.PutAsync(Name, new[] { new BackupPart(this.WriteStagedTar(2), "new"), new BackupPart(this.WriteStagedTar(3), "new") }));

            Assert.AreEqual("old", await store.GetSha256Async(Name, 1));
            Assert.AreEqual(1, await store.GetPartCountAsync(Name));
        }

        [TestMethod]
        public async Task Put_NameSplitInTheStore_ThrowsAndLeavesTheOldOne()
        {
            LocalDirectoryBackupStore store = this.CreateStore();
            await store.PutAsync(Name, new[] { new BackupPart(this.WriteStagedTar(1), "old1"), new BackupPart(this.WriteStagedTar(2), "old2") });

            await Assert.ThrowsExceptionAsync<IOException>(() => store.PutAsync(Name, new[] { new BackupPart(this.WriteStagedTar(3), "new") }));

            Assert.AreEqual(2, await store.GetPartCountAsync(Name));
            Assert.AreEqual(4, this.StoreFiles().Length);
        }

        [TestMethod]
        public async Task Put_NoParts_Throws()
        {
            await Assert.ThrowsExceptionAsync<ArgumentException>(() => this.CreateStore().PutAsync(Name, Array.Empty<BackupPart>()));
            await Assert.ThrowsExceptionAsync<ArgumentNullException>(() => this.CreateStore().PutAsync(Name, (BackupPart[])null));
        }

        [TestMethod]
        public async Task Put_TarThatCannotBeMoved_LeavesNothingInTheStore()
        {
            LocalDirectoryBackupStore store = this.CreateStore();

            await Assert.ThrowsExceptionAsync<FileNotFoundException>(() => store.PutAsync(Name, new[] { new BackupPart(Path.Combine(this.StagingFolder, "missing.tar"), "abc") }));

            Assert.AreEqual(0, this.StoreFiles().Length);
        }

        [TestMethod]
        public async Task Put_PartialFileLeftByAStoppedPut_IsReplacedAndNeverListed()
        {
            Directory.CreateDirectory(this.StoreFolder);
            File.WriteAllBytes(Path.Combine(this.StoreFolder, Name + ".tar.partial"), new byte[] { 9 });
            File.WriteAllBytes(Path.Combine(this.StoreFolder, Name + ".part001of002.tar.partial"), new byte[] { 9 });
            LocalDirectoryBackupStore store = this.CreateStore();
            Assert.AreEqual(0, (await store.ListAsync()).Count, "a partial file is no backup");

            await store.PutAsync(Name, new[] { new BackupPart(this.WriteStagedTar(1), "abc"), new BackupPart(this.WriteStagedTar(2), "def") });

            CollectionAssert.AreEquivalent(
                new[] { Name + ".tar.partial", Name + ".part001of002.tar", Name + ".part001of002.tar.sha256", Name + ".part002of002.tar", Name + ".part002of002.tar.sha256" },
                this.StoreFiles(),
                "the split put replaces its own partial files; a one-tar partial file is another put's, and is never listed");
        }

        [TestMethod]
        [DataRow("abc123", DisplayName = "the hash alone")]
        [DataRow("abc123  20261119T021530.tar\n", DisplayName = "as sha256sum writes it")]
        [DataRow("abc123 *20261119T021530.tar\r\n", DisplayName = "sha256sum's binary mode, CRLF")]
        public async Task GetSha256_HashFileInEitherFormat_GivesTheHash(string content)
        {
            Directory.CreateDirectory(this.StoreFolder);
            File.WriteAllBytes(Path.Combine(this.StoreFolder, Name + ".tar"), new byte[] { 1 });
            File.WriteAllText(Path.Combine(this.StoreFolder, Name + ".tar.sha256"), content);

            Assert.AreEqual("abc123", await this.CreateStore().GetSha256Async(Name, 1));
        }

        [TestMethod]
        public async Task List_FolderHoldingOtherFiles_ListsOnlyBackupsOldestFirst()
        {
            Directory.CreateDirectory(this.StoreFolder);
            foreach(string file in new[]
            {
                Name + ".tar", "20261101T000000.tar", "notes.tar", "20261102T000000.tar.sha256", "20261103T000000.TAR", "20261132T000000.tar", "20261105T000000.part001of002.tar",
                "20261105T000000.part002of002.tar", "20261106T000000.part1of2.tar", "20261107T000000.part000of002.tar", "20261108T000000.partABCof002.tar",
                "20261109T000000.part0001of002.tar", "20261110T000000.part001.tar", "20261111T000000.part001of001.tar", "20261112T000000.part001of0002.tar", "20261113T000000.part001of.tar",
            })
            {
                File.WriteAllBytes(Path.Combine(this.StoreFolder, file), new byte[] { 1 });
            }

            CollectionAssert.AreEqual(new[] { "20261101T000000", "20261105T000000", Name }, (await this.CreateStore().ListAsync()).ToArray());
        }

        [TestMethod]
        public async Task List_PartsWithoutTheFirst_AreNotListed()
        {
            // what a delete that stopped after the first part leaves
            Directory.CreateDirectory(this.StoreFolder);
            File.WriteAllBytes(Path.Combine(this.StoreFolder, Name + ".part002of002.tar"), new byte[] { 1 });

            Assert.AreEqual(0, (await this.CreateStore().ListAsync()).Count);
        }

        [TestMethod]
        public async Task List_NoFolder_ListsNone()
        {
            Assert.AreEqual(0, (await this.CreateStore().ListAsync()).Count);
        }

        [TestMethod]
        [DataRow(2, DisplayName = "a middle part")]
        [DataRow(3, DisplayName = "the last part")]
        public async Task GetPartCount_PartMissing_CountsByTheNamesSoReadingTheMissingPartFails(int missingPart)
        {
            LocalDirectoryBackupStore store = this.CreateStore();
            await store.PutAsync(Name, new[] { new BackupPart(this.WriteStagedTar(1), "aa"), new BackupPart(this.WriteStagedTar(2), "bb"), new BackupPart(this.WriteStagedTar(3), "cc") });
            File.Delete(Path.Combine(this.StoreFolder, Invariant($"{Name}.part{missingPart:000}of003.tar")));

            Assert.AreEqual(3, await store.GetPartCountAsync(Name));
            await Assert.ThrowsExceptionAsync<FileNotFoundException>(() => store.OpenReadAsync(Name, missingPart));
        }

        [TestMethod]
        public async Task GetPartCount_NoSuchBackup_Throws()
        {
            await Assert.ThrowsExceptionAsync<FileNotFoundException>(() => this.CreateStore().GetPartCountAsync(Name));
        }

        [TestMethod]
        public async Task Delete_Backup_RemovesTheTarAndItsHashAndNothingElse()
        {
            LocalDirectoryBackupStore store = this.CreateStore();
            await store.PutAsync(Name, new[] { new BackupPart(this.WriteStagedTar(1), "abc") });
            File.WriteAllBytes(Path.Combine(this.StoreFolder, "keep.txt"), new byte[] { 1 });

            await store.DeleteAsync(Name);

            CollectionAssert.AreEqual(new[] { "keep.txt" }, this.StoreFiles());
        }

        [TestMethod]
        public async Task Delete_SplitBackup_RemovesEveryPartAndHashAndNothingElse()
        {
            LocalDirectoryBackupStore store = this.CreateStore();
            await store.PutAsync(Name, new[] { new BackupPart(this.WriteStagedTar(1), "aa"), new BackupPart(this.WriteStagedTar(2), "bb"), new BackupPart(this.WriteStagedTar(3), "cc") });
            await store.PutAsync("20261120T000000", new[] { new BackupPart(this.WriteStagedTar(4), "dd"), new BackupPart(this.WriteStagedTar(5), "ee") });
            File.WriteAllBytes(Path.Combine(this.StoreFolder, "keep.txt"), new byte[] { 1 });

            await store.DeleteAsync(Name);

            CollectionAssert.AreEquivalent(
                new[] { "keep.txt", "20261120T000000.part001of002.tar", "20261120T000000.part001of002.tar.sha256", "20261120T000000.part002of002.tar", "20261120T000000.part002of002.tar.sha256" },
                this.StoreFiles());
            CollectionAssert.AreEqual(new[] { "20261120T000000" }, (await store.ListAsync()).ToArray());
        }

        [TestMethod]
        public async Task OneTarCalls_BackupOfOneTar_PutReadAndHashIt()
        {
            LocalDirectoryBackupStore store = this.CreateStore();
            await store.PutAsync(Name, this.WriteStagedTar(1, 2), "abc");

            Assert.AreEqual("abc", await store.GetSha256Async(Name));
            using(Stream tarStream = await store.OpenReadAsync(Name))
            using(MemoryStream readBytes = new())
            {
                await tarStream.CopyToAsync(readBytes);
                CollectionAssert.AreEqual(new byte[] { 1, 2 }, readBytes.ToArray());
            }

            CollectionAssert.AreEquivalent(new[] { Name + ".tar", Name + ".tar.sha256" }, this.StoreFiles());
        }

        [TestMethod]
        public async Task OneTarCalls_SplitBackup_ThrowSoNoPartIsReadAsTheWhole()
        {
            LocalDirectoryBackupStore store = this.CreateStore();
            await store.PutAsync(Name, new[] { new BackupPart(this.WriteStagedTar(1), "abc"), new BackupPart(this.WriteStagedTar(2), "def") });

            InvalidOperationException readFailure = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => store.OpenReadAsync(Name));
            InvalidOperationException hashFailure = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => store.GetSha256Async(Name));

            StringAssert.Contains(readFailure.Message, "2 parts");
            StringAssert.Contains(hashFailure.Message, "2 parts");
        }

        [TestMethod]
        [DataRow(0)]
        [DataRow(-1)]
        public async Task PartCalls_PartBelowOne_Throw(int part)
        {
            LocalDirectoryBackupStore store = this.CreateStore();
            await store.PutAsync(Name, new[] { new BackupPart(this.WriteStagedTar(1), "abc") });

            await Assert.ThrowsExceptionAsync<ArgumentOutOfRangeException>(() => store.OpenReadAsync(Name, part));
            await Assert.ThrowsExceptionAsync<ArgumentOutOfRangeException>(() => store.GetSha256Async(Name, part));
        }

        [TestMethod]
        [DataRow("notes", DisplayName = "not a time")]
        [DataRow("../20261119T021530", DisplayName = "a path")]
        [DataRow("20261119T02153", DisplayName = "too short")]
        [DataRow(null, DisplayName = "null")]
        public async Task Calls_NotABackupsName_Throw(string name)
        {
            LocalDirectoryBackupStore store = this.CreateStore();

            await Assert.ThrowsExceptionAsync<ArgumentException>(() => store.DeleteAsync(name));
            await Assert.ThrowsExceptionAsync<ArgumentException>(() => store.OpenReadAsync(name, 1));
            await Assert.ThrowsExceptionAsync<ArgumentException>(() => store.GetSha256Async(name, 1));
            await Assert.ThrowsExceptionAsync<ArgumentException>(() => store.GetPartCountAsync(name));
            await Assert.ThrowsExceptionAsync<ArgumentException>(() => store.PutAsync(name, new[] { new BackupPart(this.WriteStagedTar(1), "abc") }));
        }

        [TestMethod]
        public void Constructor_NoFolder_Throws()
        {
            Assert.ThrowsException<ArgumentException>(() => new LocalDirectoryBackupStore(string.Empty));
        }

        private static async Task<byte[]> ReadPartAsync(LocalDirectoryBackupStore store, int part)
        {
            using(Stream tarStream = await store.OpenReadAsync(Name, part))
            using(MemoryStream readBytes = new())
            {
                await tarStream.CopyToAsync(readBytes);
                return readBytes.ToArray();
            }
        }

        private LocalDirectoryBackupStore CreateStore()
        {
            return new LocalDirectoryBackupStore(this.StoreFolder);
        }

        private string[] StoreFiles()
        {
            return Directory.Exists(this.StoreFolder) ? Directory.GetFiles(this.StoreFolder).Select(Path.GetFileName).ToArray() : Array.Empty<string>();
        }

        private string WriteStagedTar(params byte[] bytes)
        {
            string path = Path.Combine(this.StagingFolder, Guid.NewGuid().ToString("N") + ".tar");
            File.WriteAllBytes(path, bytes);
            return path;
        }
    }
}
