// Ignore Spelling: Cbbo

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests.Export
{
    /// <summary>
    /// What an export logs: its start and end at information, a file left out, a refusal and an incomplete export kept as warnings, an
    /// incomplete export deleted at information, and a failure as an error; a logger that throws changes nothing
    /// </summary>
    [TestClass]
    public class DatabentoCacheExportLoggingTests
    {
        private const string Call = "SPXW  261016C06600000";

        private static readonly DateTime October16 = new(2026, 10, 16);

        private static readonly DateTime NowUtc = new(2026, 11, 19, 2, 15, 30, DateTimeKind.Utc);

        private CacheFixture cache;

        private FakeLogger logger;

        private string exports;

        [TestInitialize]
        public void TestInitialize()
        {
            this.cache = new CacheFixture();
            this.logger = new FakeLogger();
            this.exports = Path.Combine(this.cache.Folder, "Exports");
            Directory.CreateDirectory(this.exports);
        }

        [TestCleanup]
        public void TestCleanup()
        {
            this.cache.Dispose();
        }

        [TestMethod]
        public async Task Export_LogsItsStartAndEndAtInformation()
        {
            this.cache.SaveCbbo(Call, October16, 6600.5);

            await this.Create().ExportAsync();

            string folder = Path.Combine(this.exports, "20261119T021530");
            this.logger.AssertLogged(LogLevel.Information, "Exporting " + this.cache.Root + " to " + folder, "by Month", "1 group-month(s) listed");
            this.logger.AssertLogged(LogLevel.Information, "Exported " + this.cache.Root + " to " + folder, "1 file(s), 1 row(s), 0 file(s) left out");
            Assert.IsTrue(this.logger.Entries.All(entry => entry.Level <= LogLevel.Information));
        }

        [TestMethod]
        public async Task Export_FileLeftOut_LogsAWarning()
        {
            string unreadable = this.cache.WriteUnreadableCbbo(Call, October16);

            await this.Create().ExportAsync();

            this.logger.AssertLogged(LogLevel.Warning, "Left dataset=OPRA.PILLAR", "out of the export", Path.GetFileName(unreadable));
        }

        [TestMethod]
        public async Task Export_Refused_LogsAWarningAndNoError()
        {
            string folder = Path.Combine(this.exports, "Latest");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "notes.txt"), "mine");

            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => this.Create(OutputDirectoryMode.Fixed).ExportAsync());

            this.logger.AssertLogged(LogLevel.Warning, "Exporting " + this.cache.Root + " refused", "notes.txt");
            Assert.AreEqual(0, this.logger.Find(LogLevel.Error).Length);
        }

        [TestMethod]
        public async Task Export_Fails_LogsAnError()
        {
            this.cache.SaveCbbo(Call, October16, 6600.5);
            DatabentoCacheExport export = this.Create();
            export.OnGroupMonthExported = () => throw new IOException("The disk is full.");

            await Assert.ThrowsExceptionAsync<IOException>(() => export.ExportAsync());

            this.logger.AssertLogged(LogLevel.Error, "Exporting " + this.cache.Root, "failed", "The disk is full.");
        }

        [TestMethod]
        public async Task Export_IncompleteExportsLeft_LogsTheDeletedAtInformationAndTheKeptAsAWarning()
        {
            string deleted = this.WriteInterruptedExport("20261101T000000");
            string kept = this.WriteInterruptedExport("20261102T000000");
            File.WriteAllText(Path.Combine(kept, "mine.txt"), "someone else's");

            await this.Create().ExportAsync();

            this.logger.AssertLogged(LogLevel.Information, "Deleted " + deleted, "an export a stopped run left");
            this.logger.AssertLogged(LogLevel.Warning, "Kept " + kept, "mine.txt", "which the export did not write");
        }

        [TestMethod]
        public async Task Export_LoggerThrows_ExportsAll()
        {
            this.cache.SaveCbbo(Call, October16, 6600.5);
            this.logger = FakeLogger.Failing(0);

            CacheExportReport report = await this.Create().ExportAsync();

            Assert.AreEqual(1, report.FilesWritten.Count);
        }

        private string WriteInterruptedExport(string name)
        {
            string folder = Path.Combine(this.exports, name);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "a.parquet"), "partial");
            File.WriteAllText(Path.Combine(folder, ".exporting"), "a.parquet\n");

            return folder;
        }

        private DatabentoCacheExport Create(OutputDirectoryMode mode = OutputDirectoryMode.Timestamped)
        {
            return new DatabentoCacheExport(new CacheExportOptions
            {
                CacheRoot = this.cache.Root,
                ParentDirectory = this.exports,
                OutputDirectoryMode = mode,
                Label = mode == OutputDirectoryMode.Fixed ? "Latest" : null,
                TimeProvider = new FakeTimeProvider(NowUtc),
                Logger = this.logger,
            });
        }
    }
}
