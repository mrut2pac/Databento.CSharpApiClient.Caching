using System;
using System.Diagnostics;
using System.IO;
using System.Linq;

using Databento.CSharpApiClient.Caching.Export;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests.Export
{
    /// <summary>
    /// The journal's own guards, each on its own: a delete never leaves the export folder, by an entry or through a link, and a link in
    /// the folder is never taken for the export's
    /// </summary>
    [TestClass]
    public class ExportJournalTests
    {
        private string root;

        private string folder;

        [TestInitialize]
        public void TestInitialize()
        {
            this.root = Path.Combine(Path.GetTempPath(), "ExportJournalTests_" + Guid.NewGuid().ToString("N"));
            this.folder = Path.Combine(this.root, "Export");
            Directory.CreateDirectory(this.folder);
        }

        [TestCleanup]
        public void TestCleanup()
        {
            foreach(string link in Directory.EnumerateDirectories(this.root, "*", SearchOption.AllDirectories).Where(directory => new DirectoryInfo(directory).LinkTarget != null).ToList())
            {
                Directory.Delete(link);
            }

            Directory.Delete(this.root, recursive: true);
        }

        [TestMethod]
        [DataRow("../outside.txt")]
        [DataRow("a/../../outside.txt")]
        [DataRow("..\\outside.txt")]
        [DataRow("")]
        public void DeleteFiles_AnEntryOutsideTheFolder_NothingOutsideDeleted(string entry)
        {
            string outside = Path.Combine(this.root, "outside.txt");
            File.WriteAllText(outside, "not the export's");

            ExportJournal.DeleteFiles(this.folder, new[] { entry, outside.Replace('\\', '/') });

            Assert.IsTrue(File.Exists(outside), entry);
        }

        [TestMethod]
        public void DeleteFiles_ALinkOnTheWay_Throws_ItsTargetUntouched()
        {
            if(!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("Junctions are Windows'.");
            }

            string target = Path.Combine(this.root, "Target");
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "a.parquet"), "not the export's");
            CreateJunction(Path.Combine(this.folder, "part"), target);

            Assert.ThrowsException<InvalidOperationException>(() => ExportJournal.DeleteFiles(this.folder, new[] { "part/a.parquet" }));

            Assert.IsTrue(File.Exists(Path.Combine(target, "a.parquet")));
        }

        [TestMethod]
        public void FindForeign_AJunction_ForeignAndNotWalked()
        {
            if(!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("Junctions are Windows'.");
            }

            string target = Path.Combine(this.root, "Target");
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "a.parquet"), "not the export's");
            CreateJunction(Path.Combine(this.folder, "part"), target);

            CollectionAssert.AreEqual(new[] { "part" }, ExportJournal.FindForeign(this.folder, new[] { "part/a.parquet" }, StringComparer.OrdinalIgnoreCase));
        }

        [TestMethod]
        public void FindForeign_TheExportsFilesAndFolders_NothingForeign()
        {
            Directory.CreateDirectory(Path.Combine(this.folder, "a", "b"));
            File.WriteAllText(Path.Combine(this.folder, "a", "b", "c.parquet"), "x");
            File.WriteAllText(Path.Combine(this.folder, "a", "b", "d.parquet.writing"), "x");
            File.WriteAllText(Path.Combine(this.folder, ExportJournal.FileName), "x");

            CollectionAssert.AreEqual(Array.Empty<string>(), ExportJournal.FindForeign(this.folder, new[] { "a/b/c.parquet", "a/b/d.parquet" }, StringComparer.Ordinal));
        }

        [TestMethod]
        [DataRow("notes", "notes")]
        [DataRow("notes/inner/deeper", "notes")]
        [DataRow("a/empty", "a/empty")]
        [DataRow("a/b/empty", "a/b/empty")]
        public void FindForeign_AFolderHoldingNoFileOfTheExport_ForeignEvenWhenEmpty(string created, string foreign)
        {
            Directory.CreateDirectory(Path.Combine(this.folder, "a", "b"));
            File.WriteAllText(Path.Combine(this.folder, "a", "b", "c.parquet"), "x");
            Directory.CreateDirectory(ExportJournal.PathOf(this.folder, created));

            CollectionAssert.AreEqual(new[] { foreign }, ExportJournal.FindForeign(this.folder, new[] { "a/b/c.parquet" }, StringComparer.Ordinal));
        }

        [TestMethod]
        public void DeleteFiles_AnEntryDeletedWithItsFolder_PassedOver_TheRestDeleted()
        {
            Directory.CreateDirectory(Path.Combine(this.folder, "a", "b"));
            File.WriteAllText(Path.Combine(this.folder, "a", "b", "x.parquet"), "x");

            ExportJournal.DeleteFiles(this.folder, new[] { "gone/day=1/y.parquet", "a/b/x.parquet" });

            CollectionAssert.AreEqual(Array.Empty<string>(), Directory.GetFileSystemEntries(this.folder));
        }

        [TestMethod]
        public void DeleteFiles_TheFoldersItEmpties_Deleted_AFolderHoldingAnythingElse_Kept()
        {
            Directory.CreateDirectory(Path.Combine(this.folder, "a", "b"));
            Directory.CreateDirectory(Path.Combine(this.folder, "a", "c", "mine"));
            File.WriteAllText(Path.Combine(this.folder, "a", "b", "x.parquet"), "x");
            File.WriteAllText(Path.Combine(this.folder, "a", "c", "y.parquet"), "x");

            ExportJournal.DeleteFiles(this.folder, new[] { "a/b/x.parquet", "a/c/y.parquet" });

            Assert.IsFalse(Directory.Exists(Path.Combine(this.folder, "a", "b")));
            Assert.IsFalse(File.Exists(Path.Combine(this.folder, "a", "c", "y.parquet")));
            Assert.IsTrue(Directory.Exists(Path.Combine(this.folder, "a", "c", "mine")), "an empty folder the files listed are not in is never deleted");
            Assert.IsTrue(Directory.Exists(this.folder));
        }

        private static void CreateJunction(string junction, string target)
        {
            using Process process = Process.Start(new ProcessStartInfo("cmd.exe", Invariant($"/c mklink /J \"{junction}\" \"{target}\""))
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            process.WaitForExit();
            Assert.AreEqual(0, process.ExitCode, process.StandardError.ReadToEnd());
        }
    }
}
