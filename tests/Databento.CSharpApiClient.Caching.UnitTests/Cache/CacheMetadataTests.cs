using System;
using System.IO;
using System.Text.Json;

using Databento.CSharpApiClient.Caching.Cache;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests.Cache
{
    [TestClass]
    public class CacheMetadataTests
    {
        private string directory;

        private string Root => Path.Combine(this.directory, "Cache");

        private string MetadataPath => Path.Combine(this.Root, "metadata.json");

        [TestInitialize]
        public void TestInitialize()
        {
            this.directory = Path.Combine(Path.GetTempPath(), "CacheMetadataTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(this.directory);
        }

        [TestCleanup]
        public void TestCleanup()
        {
            if(Directory.Exists(this.directory))
            {
                Directory.Delete(this.directory, recursive: true);
            }
        }

        [TestMethod]
        public void Read_RootWithoutMetadata_ReturnsNull()
        {
            Assert.IsNull(CacheMetadata.Read(this.Root), "a missing root");

            Directory.CreateDirectory(this.Root);
            Assert.IsNull(CacheMetadata.Read(this.Root), "an empty root");
        }

        [TestMethod]
        public void EnsureCreated_MissingRoot_CreatesItWithTheMetadataOfThisBuild()
        {
            CacheMetadata metadata = CacheMetadata.EnsureCreated(this.Root);

            Assert.AreEqual(2, metadata.FormatVersion);
            Assert.AreEqual("UTC", metadata.DayCutoff);
            CollectionAssert.AreEqual(new[] { this.MetadataPath }, Directory.GetFiles(this.Root), "no temporary file is left");
            using(JsonDocument document = JsonDocument.Parse(File.ReadAllText(this.MetadataPath)))
            {
                Assert.AreEqual(2, document.RootElement.GetProperty("format_version").GetInt32());
                Assert.AreEqual("UTC", document.RootElement.GetProperty("day_cutoff").GetString());
            }
        }

        [TestMethod]
        public void Read_MetadataEnsureCreatedWrote_IsRead()
        {
            CacheMetadata.EnsureCreated(this.Root);

            CacheMetadata metadata = CacheMetadata.Read(this.Root);

            Assert.AreEqual(2, metadata.FormatVersion);
            Assert.AreEqual("UTC", metadata.DayCutoff);
        }

        [TestMethod]
        public void EnsureCreated_RootWithMetadata_LeavesItAsItIs()
        {
            Directory.CreateDirectory(this.Root);
            const string Json = "{ \"day_cutoff\": \"UTC\", \"format_version\": 2, \"written_by\": \"another build\" }";
            File.WriteAllText(this.MetadataPath, Json);

            CacheMetadata metadata = CacheMetadata.EnsureCreated(this.Root);

            Assert.AreEqual("UTC", metadata.DayCutoff);
            Assert.AreEqual(Json, File.ReadAllText(this.MetadataPath));
        }

        [TestMethod]
        [DataRow("{\"format_version\":5,\"day_cutoff\":\"UTC\",\"archive_format\":\"dbnpack\"}", DisplayName = "another format version")]
        [DataRow("{\"format_version\":0,\"day_cutoff\":\"UTC\"}", DisplayName = "a format version no release writes")]
        [DataRow("{\"format_version\":3,\"day_cutoff\":\"UTC\"}", DisplayName = "version 3 with no archive format")]
        [DataRow("{\"format_version\":3,\"day_cutoff\":\"UTC\",\"archive_format\":\"orc\"}", DisplayName = "an archive format of no build")]
        [DataRow("{\"format_version\":3,\"day_cutoff\":\"UTC\",\"archive_format\":\"DbnPack\"}", DisplayName = "the archive format in another case")]
        [DataRow("{\"format_version\":1,\"day_cutoff\":\"ET\"}", DisplayName = "another cutoff")]
        [DataRow("{\"format_version\":1,\"day_cutoff\":\"utc\"}", DisplayName = "the cutoff in another case")]
        [DataRow("{\"format_version\":1}", DisplayName = "no cutoff")]
        [DataRow("{\"day_cutoff\":\"UTC\"}", DisplayName = "no format version")]
        [DataRow("{\"format_version\":\"1\",\"day_cutoff\":\"UTC\"}", DisplayName = "a format version that is no number")]
        [DataRow("{\"format_version\":1.5,\"day_cutoff\":\"UTC\"}", DisplayName = "a format version that is no integer")]
        [DataRow("[]", DisplayName = "no object")]
        [DataRow("not json", DisplayName = "not JSON")]
        [DataRow("", DisplayName = "empty")]
        public void ReadAndEnsureCreated_MetadataThisBuildDoesNotAccept_Throw(string json)
        {
            Directory.CreateDirectory(this.Root);
            File.WriteAllText(this.MetadataPath, json);

            Assert.ThrowsException<InvalidDataException>(() => CacheMetadata.Read(this.Root));
            Assert.ThrowsException<InvalidDataException>(() => CacheMetadata.EnsureCreated(this.Root));
            Assert.AreEqual(json, File.ReadAllText(this.MetadataPath), "a file this build does not accept is never replaced");
        }

        [TestMethod]
        [DataRow("{\"format_version\":5,\"day_cutoff\":\"UTC\",\"archive_format\":\"dbnpack\"}", "format version 5", DisplayName = "a newer format version")]
        [DataRow("{\"format_version\":3,\"day_cutoff\":\"UTC\",\"archive_format\":\"orc\"}", "archive format 'orc'", DisplayName = "a newer archive format")]
        [DataRow("{\"format_version\":2,\"day_cutoff\":\"ET\"}", "day cutoff 'ET'", DisplayName = "a newer day cutoff")]
        public void Read_CacheANewerVersionWrote_SaysToUpgrade(string json, string what)
        {
            Directory.CreateDirectory(this.Root);
            File.WriteAllText(this.MetadataPath, json);

            InvalidDataException exception = Assert.ThrowsException<InvalidDataException>(() => CacheMetadata.Read(this.Root));

            StringAssert.Contains(exception.Message, what);
            StringAssert.Contains(exception.Message, "a newer version of Databento.CSharpApiClient.Caching");
            StringAssert.Contains(exception.Message, "Upgrade the package to open this cache");
        }

        [TestMethod]
        public void Read_FormatVersionNoReleaseWrites_DoesNotSayToUpgrade()
        {
            Directory.CreateDirectory(this.Root);
            File.WriteAllText(this.MetadataPath, "{\"format_version\":0,\"day_cutoff\":\"UTC\"}");

            InvalidDataException exception = Assert.ThrowsException<InvalidDataException>(() => CacheMetadata.Read(this.Root));

            StringAssert.Contains(exception.Message, "which no version of Databento.CSharpApiClient.Caching writes");
            Assert.IsFalse(exception.Message.Contains("Upgrade", StringComparison.Ordinal));
        }

        [TestMethod]
        [DataRow(3, "parquet", (int)ArchiveFormat.Parquet)]
        [DataRow(3, "dbnpack", (int)ArchiveFormat.DbnPack)]
        [DataRow(4, "parquet", (int)ArchiveFormat.Parquet)]
        [DataRow(4, "dbnpack", (int)ArchiveFormat.DbnPack)]
        public void ReadAndEnsureCreated_Version3Or4Cache_ReadItsArchiveFormat(int formatVersion, string name, int format)
        {
            string json = Metadata(formatVersion, name);
            Directory.CreateDirectory(this.Root);
            File.WriteAllText(this.MetadataPath, json);

            Assert.AreEqual((ArchiveFormat)format, CacheMetadata.Read(this.Root).ArchiveFormat);
            Assert.AreEqual((ArchiveFormat)format, CacheMetadata.EnsureCreated(this.Root).ArchiveFormat);
            Assert.AreEqual(formatVersion, CacheMetadata.Read(this.Root).FormatVersion);
            Assert.AreEqual(json, File.ReadAllText(this.MetadataPath));
        }

        [TestMethod]
        public void EnsureCreated_NewCache_IsVersion2OfParquetAsBefore()
        {
            CacheMetadata metadata = CacheMetadata.EnsureCreated(this.Root);

            Assert.AreEqual(CacheMetadata.CurrentFormatVersion, metadata.FormatVersion);
            Assert.AreEqual(ArchiveFormat.Parquet, metadata.ArchiveFormat);
            StringAssert.DoesNotMatch(File.ReadAllText(this.MetadataPath), new System.Text.RegularExpressions.Regex("archive_format"), "a version 2 cache is written as before, for older builds");
        }

        [TestMethod]
        public void SetArchiveFormat_Version2CacheToDbnPack_MarksItVersion4AndKeeps4BackInParquet()
        {
            CacheMetadata.EnsureCreated(this.Root);

            CacheMetadata set = CacheMetadata.SetArchiveFormat(this.Root, ArchiveFormat.DbnPack);

            Assert.AreEqual(CacheMetadata.DbnPack02FormatVersion, set.FormatVersion);
            Assert.AreEqual(ArchiveFormat.DbnPack, set.ArchiveFormat);
            CacheMetadata read = CacheMetadata.Read(this.Root);
            Assert.AreEqual(CacheMetadata.DbnPack02FormatVersion, read.FormatVersion);
            Assert.AreEqual(ArchiveFormat.DbnPack, read.ArchiveFormat);
            Assert.AreEqual("UTC", read.DayCutoff);

            CacheMetadata back = CacheMetadata.SetArchiveFormat(this.Root, ArchiveFormat.Parquet);
            Assert.AreEqual(CacheMetadata.DbnPack02FormatVersion, back.FormatVersion, "a cache that may hold DBNPK02 files keeps version 4");
            Assert.AreEqual(ArchiveFormat.Parquet, CacheMetadata.Read(this.Root).ArchiveFormat);
        }

        [TestMethod]
        public void SetArchiveFormat_Version2CacheToParquet_MarksItVersion3()
        {
            CacheMetadata.EnsureCreated(this.Root);

            CacheMetadata set = CacheMetadata.SetArchiveFormat(this.Root, ArchiveFormat.Parquet);

            Assert.AreEqual(CacheMetadata.ArchiveFormatVersion, set.FormatVersion, "a Parquet cache stays readable by 1.8 and 1.9");
            Assert.AreEqual(CacheMetadata.ArchiveFormatVersion, CacheMetadata.Read(this.Root).FormatVersion);
        }

        [TestMethod]
        [DataRow(3, "dbnpack", (int)ArchiveFormat.DbnPack, true, DisplayName = "a 1.9 DbnPack cache, whose next files are DBNPK02")]
        [DataRow(4, "dbnpack", (int)ArchiveFormat.DbnPack, false, DisplayName = "a version 4 DbnPack cache")]
        [DataRow(3, "parquet", (int)ArchiveFormat.Parquet, false, DisplayName = "a version 3 Parquet cache staying Parquet")]
        [DataRow(3, "parquet", (int)ArchiveFormat.DbnPack, true, DisplayName = "a Parquet cache set to DbnPack")]
        [DataRow(4, "dbnpack", (int)ArchiveFormat.Parquet, true, DisplayName = "a DbnPack cache set to Parquet")]
        public void MustRecord_FormatAndVersion_SaysWhetherACompactionRecordsIt(int formatVersion, string recorded, int compactedIn, bool mustRecord)
        {
            Directory.CreateDirectory(this.Root);
            File.WriteAllText(this.MetadataPath, Metadata(formatVersion, recorded));

            Assert.AreEqual(mustRecord, CacheMetadata.Read(this.Root).MustRecord((ArchiveFormat)compactedIn));
        }

        private static string Metadata(int formatVersion, string archiveFormat)
        {
            return "{\"format_version\":" + formatVersion + ",\"day_cutoff\":\"UTC\",\"archive_format\":\"" + archiveFormat + "\"}";
        }

        [TestMethod]
        public void ReadAndEnsureCreated_Version1Cache_MarkItVersion2AndReadIt()
        {
            // a cache of JSON day files only, which this build reads as they are; an older build refuses it once it is marked
            foreach(Func<string, CacheMetadata> open in new Func<string, CacheMetadata>[] { root => CacheMetadata.Read(root), CacheMetadata.EnsureCreated })
            {
                Directory.CreateDirectory(this.Root);
                File.WriteAllText(this.MetadataPath, "{\"format_version\":1,\"day_cutoff\":\"UTC\"}");

                CacheMetadata metadata = open(this.Root);

                Assert.AreEqual(2, metadata.FormatVersion);
                Assert.AreEqual("UTC", metadata.DayCutoff);
                using(JsonDocument document = JsonDocument.Parse(File.ReadAllText(this.MetadataPath)))
                {
                    Assert.AreEqual(2, document.RootElement.GetProperty("format_version").GetInt32());
                    Assert.AreEqual("UTC", document.RootElement.GetProperty("day_cutoff").GetString());
                }

                CollectionAssert.AreEqual(new[] { this.MetadataPath }, Directory.GetFiles(this.Root), "no temporary file is left");
            }
        }

        [TestMethod]
        public void Read_Version1CacheThatCannotBeMarked_IsReadAsVersion2()
        {
            // a read-only copy, such as a restored backup used as it is: nothing can be saved into it either
            if(!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("A read-only file blocks its replacement on Windows only.");
            }

            Directory.CreateDirectory(this.Root);
            const string Json = "{\"format_version\":1,\"day_cutoff\":\"UTC\"}";
            File.WriteAllText(this.MetadataPath, Json);
            File.SetAttributes(this.MetadataPath, FileAttributes.ReadOnly);
            try
            {
                CacheMetadata metadata = CacheMetadata.Read(this.Root);

                Assert.AreEqual(2, metadata.FormatVersion);
                Assert.AreEqual(Json, File.ReadAllText(this.MetadataPath));
                CollectionAssert.AreEqual(new[] { this.MetadataPath }, Directory.GetFiles(this.Root), "no temporary file is left");
            }
            finally
            {
                File.SetAttributes(this.MetadataPath, FileAttributes.Normal);
            }
        }

        [TestMethod]
        public void Read_Version1CacheNotToBeMarked_IsReadAsVersion2AndLeftAsItIs()
        {
            // a dry run or a backup, which change nothing in the cache
            Directory.CreateDirectory(this.Root);
            const string Json = "{\"format_version\":1,\"day_cutoff\":\"UTC\"}";
            File.WriteAllText(this.MetadataPath, Json);

            CacheMetadata metadata = CacheMetadata.Read(this.Root, markLegacyAsCurrent: false);

            Assert.AreEqual(2, metadata.FormatVersion);
            Assert.AreEqual(Json, File.ReadAllText(this.MetadataPath));
        }

        [TestMethod]
        public void EnsureCreated_Version1CacheThatCannotBeMarked_ThrowsAndLeavesItAsItIs()
        {
            // nothing is saved into a cache an older build would still open: it would take the DBN day files for missing days
            if(!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("A read-only file blocks its replacement on Windows only.");
            }

            Directory.CreateDirectory(this.Root);
            const string Json = "{\"format_version\":1,\"day_cutoff\":\"UTC\"}";
            File.WriteAllText(this.MetadataPath, Json);
            File.SetAttributes(this.MetadataPath, FileAttributes.ReadOnly);
            try
            {
                Assert.ThrowsException<IOException>(() => CacheMetadata.EnsureCreated(this.Root));

                Assert.AreEqual(Json, File.ReadAllText(this.MetadataPath));
                CollectionAssert.AreEqual(new[] { this.MetadataPath }, Directory.GetFiles(this.Root), "no temporary file is left");
            }
            finally
            {
                File.SetAttributes(this.MetadataPath, FileAttributes.Normal);
            }
        }

        [TestMethod]
        public void Read_NoRoot_Throws()
        {
            Assert.ThrowsException<ArgumentException>(() => CacheMetadata.Read(string.Empty));
            Assert.ThrowsException<ArgumentNullException>(() => CacheMetadata.Read(null));
        }
    }
}
