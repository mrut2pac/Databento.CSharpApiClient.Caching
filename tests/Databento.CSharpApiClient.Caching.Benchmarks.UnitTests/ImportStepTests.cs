using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Archive;
using Databento.CSharpApiClient.Caching.Cache;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.Benchmarks.UnitTests
{
    [TestClass]
    public sealed class ImportStepTests
    {
        private static readonly DateTime Day = new(2026, 10, 16, 0, 0, 0, DateTimeKind.Utc);

        [TestMethod]
        public async Task ImportAsync_DayFiles_CopiesThemIntoReferenceAndCacheAndLeavesTheSourceAlone()
        {
            using TestCache source = new();
            source.WriteCbbo("SPXW  261016C06600000", Day);
            source.WriteBbo("MESZ6", Day);
            string[] before = TestCache.Snapshot(source.Root);
            string reference = Path.Combine(source.Folder, "reference");
            string cache = Path.Combine(source.Folder, "cache");

            ImportResult result = await ImportStep.ImportAsync(source.Root, reference, cache, 2, null, null, CancellationToken.None);

            CollectionAssert.AreEqual(before, TestCache.Snapshot(source.Root));
            CollectionAssert.AreEqual(before, TestCache.Snapshot(reference));
            CollectionAssert.AreEqual(before, TestCache.Snapshot(cache));
            Assert.AreEqual(0, result.ArchiveFilesUnpacked);
            Assert.AreEqual(2, result.DayFiles);
        }

        [TestMethod]
        public async Task ImportAsync_CopyProgress_TellsEachCopyThroughToItsLastFile()
        {
            using TestCache source = new();
            source.WriteCbbo("SPXW  261016C06600000", Day);
            source.WriteCbbo("SPXW  261016P06600000", Day);
            source.WriteBbo("MESZ6", Day);
            ConcurrentQueue<ImportCopyProgress> seen = new();

            ImportResult result = await ImportStep.ImportAsync(
                source.Root,
                Path.Combine(source.Folder, "reference"),
                Path.Combine(source.Folder, "cache"),
                2,
                new Collect<ImportCopyProgress>(seen),
                null,
                CancellationToken.None);

            ImportCopyProgress[][] copies = seen.GroupBy(report => report.Copy).Select(copy => copy.ToArray()).ToArray();
            Assert.AreEqual(2, copies.Length);
            foreach(ImportCopyProgress[] copy in copies)
            {
                Assert.AreEqual(result.SourceFiles, copy.Length);
                Assert.AreEqual(result.SourceFiles, copy.Max(report => report.FilesDone));
                Assert.AreEqual(result.SourceBytes, copy.Max(report => report.BytesDone));
                Assert.IsTrue(copy.All(report => report.Files == result.SourceFiles && report.Bytes == result.SourceBytes && report.BytesDone <= report.Bytes));
            }
        }

        [TestMethod]
        [DataRow(ArchiveFormat.Parquet)]
        [DataRow(ArchiveFormat.DbnPack)]
        public async Task ImportAsync_CompactedSource_UnpacksTheCopiesIntoDayFilesAndLeavesTheSourceCompacted(ArchiveFormat format)
        {
            using TestCache source = new();
            source.WriteCbbo("SPXW  261016C06600000", Day);
            source.WriteCbbo("SPXW  261016P06600000", Day);
            source.WriteBbo("MESZ6", Day);
            string[] dayFiles = DayFileNames(source.Root);
            await new DatabentoArchiveCompactor(new ArchiveCompactorOptions { CacheRoot = source.Root, ArchiveFormat = format }).CompactAsync(CancellationToken.None);
            string[] compacted = TestCache.Snapshot(source.Root);
            string reference = Path.Combine(source.Folder, "reference");
            string cache = Path.Combine(source.Folder, "cache");

            ImportResult result = await ImportStep.ImportAsync(source.Root, reference, cache, 2, null, null, CancellationToken.None);

            CollectionAssert.AreEqual(compacted, TestCache.Snapshot(source.Root));
            Assert.AreEqual(2, result.ArchiveFilesUnpacked);
            Assert.AreEqual(3, result.DayFiles);
            foreach(string root in new[] { reference, cache })
            {
                Assert.AreEqual(0, ArchiveFileName.ListArchiveFiles(root, SearchOption.AllDirectories).Length);
                CollectionAssert.AreEquivalent(dayFiles, DayFileNames(root));
            }
        }

        [TestMethod]
        public async Task ImportAsync_OwnerLockInTheSourceRoot_IsNotCopied()
        {
            using TestCache source = new();
            string dayFile = source.WriteCbbo("SPXW  261016C06600000", Day);
            File.WriteAllText(Path.Combine(source.Root, CacheOwnerLock.FileName), string.Empty);
            string nested = Path.Combine(Path.GetRelativePath(source.Root, Path.GetDirectoryName(dayFile)), CacheOwnerLock.FileName);
            File.WriteAllText(Path.Combine(source.Root, nested), "a file of that name below the root is no lock");
            string reference = Path.Combine(source.Folder, "reference");
            string cache = Path.Combine(source.Folder, "cache");

            await ImportStep.ImportAsync(source.Root, reference, cache, 2, null, null, CancellationToken.None);

            foreach(string root in new[] { reference, cache })
            {
                Assert.IsFalse(File.Exists(Path.Combine(root, CacheOwnerLock.FileName)));
                Assert.IsTrue(File.Exists(Path.Combine(root, nested)));
                Assert.IsTrue(File.Exists(Path.Combine(root, CacheMetadata.FileName)));
            }
        }

        [TestMethod]
        public async Task ImportAsync_ReferenceNotEmpty_Throws()
        {
            using TestCache source = new();
            source.WriteCbbo("SPXW  261016C06600000", Day);
            string reference = Path.Combine(source.Folder, "reference");
            Directory.CreateDirectory(reference);
            File.WriteAllText(Path.Combine(reference, "left.txt"), "an earlier import");

            await Assert.ThrowsExceptionAsync<InvalidDataException>(() => ImportStep.ImportAsync(source.Root, reference, Path.Combine(source.Folder, "cache"), 2, null, null, CancellationToken.None));
        }

        [TestMethod]
        public async Task ImportAsync_SourceIsNoCache_Throws()
        {
            using TestCache source = new();
            string folder = Path.Combine(source.Folder, "nothing");
            Directory.CreateDirectory(folder);

            await Assert.ThrowsExceptionAsync<InvalidDataException>(
                () => ImportStep.ImportAsync(folder, Path.Combine(source.Folder, "reference"), Path.Combine(source.Folder, "cache"), 2, null, null, CancellationToken.None));
        }

        [TestMethod]
        public async Task ImportAsync_MaintenanceRunningOnTheSource_Throws()
        {
            using TestCache source = new();
            source.WriteCbbo("SPXW  261016C06600000", Day);
            File.WriteAllText(Path.Combine(source.Root, CacheRootLock.FileName), string.Empty);

            InvalidDataException refused = await Assert.ThrowsExceptionAsync<InvalidDataException>(
                () => ImportStep.ImportAsync(source.Root, Path.Combine(source.Folder, "reference"), Path.Combine(source.Folder, "cache"), 2, null, null, CancellationToken.None));

            StringAssert.Contains(refused.Message, "compaction, backup or unpack");
        }

        [TestMethod]
        public async Task ImportAsync_NothingTheClientServes_Throws()
        {
            using TestCache source = new();

            await Assert.ThrowsExceptionAsync<InvalidDataException>(
                () => ImportStep.ImportAsync(source.Root, Path.Combine(source.Folder, "reference"), Path.Combine(source.Folder, "cache"), 2, null, null, CancellationToken.None));
        }

        [TestMethod]
        public async Task ImportAsync_VersionOneSource_MarksTheCopiesAndLeavesTheSourceAsItWas()
        {
            using TestCache source = new();
            source.WriteCbbo("SPXW  261016C06600000", Day);
            string metadata = Path.Combine(source.Root, CacheMetadata.FileName);
            File.WriteAllText(metadata, """{ "format_version": 1, "day_cutoff": "UTC" }""");
            string reference = Path.Combine(source.Folder, "reference");
            string cache = Path.Combine(source.Folder, "cache");

            ImportResult result = await ImportStep.ImportAsync(source.Root, reference, cache, 2, null, null, CancellationToken.None);

            Assert.AreEqual(1, result.DayFiles);
            StringAssert.Contains(File.ReadAllText(metadata), "\"format_version\": 1");
            Assert.AreEqual(CacheMetadata.CurrentFormatVersion, CacheMetadata.ReadUnmarked(reference).FormatVersion);
            Assert.AreEqual(CacheMetadata.CurrentFormatVersion, CacheMetadata.ReadUnmarked(cache).FormatVersion);
        }

        private static string[] DayFileNames(string root)
        {
            return Directory.EnumerateFiles(root, "*" + DayFileName.Extension, SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(root, path))
                .ToArray();
        }

        /// <summary>
        /// Keeps every report on the thread that tells it, as the import's copies tell them
        /// </summary>
        private sealed class Collect<T> : IProgress<T>
        {
            private readonly ConcurrentQueue<T> seen;

            public Collect(ConcurrentQueue<T> seen)
            {
                this.seen = seen;
            }

            public void Report(T value)
            {
                this.seen.Enqueue(value);
            }
        }
    }
}
