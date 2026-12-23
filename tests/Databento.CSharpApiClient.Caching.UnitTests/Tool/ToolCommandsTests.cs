// Ignore Spelling: Cbbo

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Cache;
using Databento.CSharpApiClient.Caching.Tool;
using Databento.CSharpApiClient.Caching.Tool.Commands;
using Databento.CSharpApiClient.Caching.UnitTests.Archive;
using Databento.CSharpApiClient.Caching.UnitTests.Verify;
using Databento.CSharpApiClient.DataModel;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests.Tool
{
    [TestClass]
    public sealed class ToolCommandsTests
    {
        private const string Call = "SPXW  261016C06600000";

        private const string Put = "SPXW  261016P06600000";

        private const string Stock = "QQQ";

        private static readonly DateTime Day = new(2026, 10, 16);

        private CacheFixture cache;

        private string BackupFolder => Path.Combine(this.cache.Folder, "Backups");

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
        public async Task Help_SaysTheToolIsNotDatabentos()
        {
            ToolRun run = await this.RunAsync("--help");

            Assert.AreEqual(ExitCode.Success, run.ExitCode);
            StringAssert.Contains(run.Output, "Not made or endorsed by Databento.");
            foreach(string command in new[] { "compact", "unpack", "backup", "restore", "export", "info", "verify", "show" })
            {
                StringAssert.Contains(run.Output, "  " + command);
            }
        }

        [TestMethod]
        public async Task UnknownOption_IsAUsageError()
        {
            ToolRun run = await this.RunAsync("verify", "--no-such-option");

            Assert.AreEqual(ExitCode.Usage, run.ExitCode, run.ToString());
            StringAssert.Contains(run.Error, "--no-such-option");
        }

        [TestMethod]
        public async Task NoCacheRootToBeFound_IsAUsageError()
        {
            string outside = Path.Combine(this.cache.Folder, "Outside");
            Directory.CreateDirectory(outside);

            ToolRun run = await ToolRun.RunAsync(outside, new[] { "info" });

            Assert.AreEqual(ExitCode.Usage, run.ExitCode, run.ToString());
            StringAssert.Contains(run.Error, "No cache root");
        }

        [TestMethod]
        public async Task Info_Json_WritesTheLibrarysReport_FoundFromInsideTheCache()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5);
            Directory.CreateDirectory(this.cache.CbboDirectory);

            ToolRun run = await ToolRun.RunAsync(this.cache.CbboDirectory, new[] { "info", "--json" });

            Assert.AreEqual(ExitCode.Success, run.ExitCode, run.ToString());
            using(JsonDocument report = JsonDocument.Parse(run.Output))
            {
                Assert.AreEqual(this.cache.Root, report.RootElement.GetProperty("CacheRoot").GetString());
                JsonElement schema = report.RootElement.GetProperty("Schemas")[0];
                Assert.AreEqual(CacheFixture.Cbbo, schema.GetProperty("Schema").GetString());
                Assert.AreEqual(1, schema.GetProperty("DayFileCount").GetInt64());
            }
        }

        [TestMethod]
        public async Task Info_Text_ListsTheSchemaAndBackups()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5);
            Directory.CreateDirectory(this.BackupFolder);

            ToolRun run = await this.RunAsync("info", "--backup-folder", this.BackupFolder);

            Assert.AreEqual(ExitCode.Success, run.ExitCode, run.ToString());
            StringAssert.Contains(run.Output, "OPRA.PILLAR cbbo-1m: 1 symbol(s), 1 symbol-day(s), 2026-10-16 to 2026-10-16");
            StringAssert.Contains(run.Output, "No backups.");
        }

        [TestMethod]
        public async Task Info_Text_WritesProgressToTheErrorOutput_AndEachSchemaBeforeTheHeaderAndTotal()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5);
            this.cache.SaveCbbo(Call, Day.AddMonths(-1), 6600.5);
            this.cache.SaveDayFile(CacheFixture.Opra, Schema.ConsolidatedBBO1Sec, Put, Day, CacheFixture.CbboRecord(Day, 6600.5, 0));

            ToolRun run = await this.RunAsync("info");

            Assert.AreEqual(ExitCode.Success, run.ExitCode, run.ToString());
            string[] progressLines = run.Error.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.AreEqual(3, progressLines.Length, "a progress line a month folder: " + run.Error);
            StringAssert.Contains(progressLines[^1], "100.0%");
            StringAssert.Contains(progressLines[^1], CacheFixture.Opra);
            int cacheLine = run.Output.IndexOf("Cache ", StringComparison.Ordinal);
            int minute = run.Output.IndexOf("OPRA.PILLAR cbbo-1m: 1 symbol(s), 2 symbol-day(s)", StringComparison.Ordinal);
            int second = run.Output.IndexOf("OPRA.PILLAR cbbo-1s: 1 symbol(s), 1 symbol-day(s)", StringComparison.Ordinal);
            int header = run.Output.IndexOf("format version", StringComparison.Ordinal);
            int total = run.Output.IndexOf("Total ", StringComparison.Ordinal);
            Assert.IsTrue(cacheLine == 0 && minute > 0 && second > 0 && header > Math.Max(minute, second) && total > header, run.Output);
            Assert.AreEqual(1, CountOf(run.Output, "OPRA.PILLAR cbbo-1m:"), "each schema written once");
            Assert.AreEqual(2, CountOf(run.Output, InfoCommand.SchemaSeparator), "a separator after each schema's block");
        }

        [TestMethod]
        public async Task Info_Text_WritesEachSchemaAsItCompletes_BeforeTheReadEnds()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5);
            this.cache.SaveCbbo(Call, Day.AddMonths(-1), 6600.5);
            this.cache.SaveDayFile(CacheFixture.Opra, Schema.ConsolidatedBBO1Sec, Put, Day, CacheFixture.CbboRecord(Day, 6600.5, 0));
            using(StringWriter both = new())
            {
                // the output and the progress in one log, in the order they were written
                ToolContext context = new()
                {
                    Output = both,
                    Error = both,
                    Input = new StringReader(string.Empty),
                    IsInputRedirected = true,
                    EnvironmentCacheRoot = null,
                    CurrentDirectory = this.cache.Root,
                    IsProcessRunning = _ => false,
                };

                int exitCode = await ToolApp.RunAsync(new[] { "info" }, context, CancellationToken.None);

                string log = both.ToString();
                Assert.AreEqual(ExitCode.Success, exitCode, log);
                int minute = log.IndexOf("OPRA.PILLAR cbbo-1m:", StringComparison.Ordinal);
                int second = log.IndexOf("OPRA.PILLAR cbbo-1s:", StringComparison.Ordinal);
                int done = log.IndexOf("100.0%", StringComparison.Ordinal);
                Assert.IsTrue(minute >= 0 && minute < done, "the minute schema is written while the second is still being read: " + log);
                Assert.IsTrue(second >= 0 && second < done, log);
                Assert.AreEqual(1, CountOf(log, "OPRA.PILLAR cbbo-1s:"), log);
            }
        }

        [TestMethod]
        public async Task Info_Quiet_WritesNoProgress_ButEverySchema()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5);

            ToolRun run = await this.RunAsync("info", "--quiet");

            Assert.AreEqual(ExitCode.Success, run.ExitCode, run.ToString());
            Assert.AreEqual(string.Empty, run.Error);
            StringAssert.Contains(run.Output, "OPRA.PILLAR cbbo-1m: 1 symbol(s), 1 symbol-day(s)");
        }

        [TestMethod]
        public async Task Info_Json_WritesOneDocument_WithEverySchema_AndProgressOnlyToTheErrorOutput()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5);
            this.cache.SaveDayFile(CacheFixture.Opra, Schema.ConsolidatedBBO1Sec, Put, Day, CacheFixture.CbboRecord(Day, 6600.5, 0));

            ToolRun run = await this.RunAsync("info", "--json");

            Assert.AreEqual(ExitCode.Success, run.ExitCode, run.ToString());
            using(JsonDocument report = JsonDocument.Parse(run.Output))
            {
                Assert.AreEqual(2, report.RootElement.GetProperty("Schemas").GetArrayLength());
            }

            StringAssert.Contains(run.Error, "100.0%");
        }

        private static int CountOf(string text, string value)
        {
            int count = 0;
            for(int at = text.IndexOf(value, StringComparison.Ordinal); at >= 0; at = text.IndexOf(value, at + value.Length, StringComparison.Ordinal))
            {
                count++;
            }

            return count;
        }

        [TestMethod]
        public async Task Verify_CleanCache_Succeeds()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5);

            ToolRun run = await this.RunAsync("verify", "-q");

            Assert.AreEqual(ExitCode.Success, run.ExitCode, run.ToString());
            StringAssert.Contains(run.Output, "No failures.");
            Assert.AreEqual(string.Empty, run.Error);
        }

        [TestMethod]
        public async Task Verify_UnreadableFile_ExitsPartlyFailed_AndNamesIt()
        {
            string path = this.cache.WriteUnreadableCbbo(Call, Day);

            ToolRun run = await this.RunAsync("verify");

            Assert.AreEqual(ExitCode.PartlyFailed, run.ExitCode, run.ToString());
            StringAssert.Contains(run.Output, Path.GetRelativePath(this.cache.Root, path));
            StringAssert.Contains(run.Error, "100.0%", "progress goes to the error output");
        }

        [TestMethod]
        public async Task Verify_RestoreInProgress_IsRefused()
        {
            CacheRestoreMarker.Write(this.cache.Root, "20261101T000000", DateTime.UtcNow);

            ToolRun run = await this.RunAsync("verify");

            Assert.AreEqual(ExitCode.Refused, run.ExitCode, run.ToString());
            StringAssert.Contains(run.Error, "being restored");
        }

        [TestMethod]
        public async Task Verify_Canceled_ExitsCanceled()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5);
            using(CancellationTokenSource canceled = new())
            {
                canceled.Cancel();

                ToolRun run = await ToolRun.RunAsync(this.cache.Root, new[] { "verify", "-q" }, cancellationToken: canceled.Token);

                Assert.AreEqual(ExitCode.Canceled, run.ExitCode, run.ToString());
            }
        }

        [TestMethod]
        public async Task Compact_DryRun_ChangesNothing_AndReportsAsJson()
        {
            string path = this.cache.SaveCbbo(Call, Day, 6600.5);

            ToolRun run = await this.RunAsync("compact", "--dry-run", "--dry-run-folder", this.cache.DryRunFolder, "--json", "-q");

            Assert.AreEqual(ExitCode.Success, run.ExitCode, run.ToString());
            Assert.IsTrue(File.Exists(path));
            using(JsonDocument report = JsonDocument.Parse(run.Output))
            {
                Assert.IsTrue(report.RootElement.GetProperty("DryRun").GetBoolean());
                Assert.AreEqual(1, report.RootElement.GetProperty("GroupsCompacted").GetInt32());
            }
        }

        [TestMethod]
        public async Task Compact_DryRunWithoutAFolder_WritesBesideTheCacheRoot_AndChangesNothing()
        {
            string path = this.cache.SaveCbbo(Call, Day, 6600.5);
            string besideTheRoot = this.cache.Root.TrimEnd(Path.DirectorySeparatorChar) + ".compact-dry-run";

            ToolRun run = await this.RunAsync("compact", "--dry-run", "--archive-format", "DbnPack", "-q");

            Assert.AreEqual(ExitCode.Success, run.ExitCode, run.ToString());
            Assert.IsTrue(File.Exists(path), "the day file stays in the cache");
            Assert.IsTrue(Directory.Exists(besideTheRoot) && Directory.EnumerateFiles(besideTheRoot, "*", SearchOption.AllDirectories).Any(), "the dry run writes beside the root");
            StringAssert.Contains(run.Output, "The dry run's files are in " + besideTheRoot + ", 1 file(s), ");
            StringAssert.Contains(run.Output, ", kept for you to look at or delete.");
            StringAssert.Contains(run.Output, "1 group(s) compacted");
        }

        [TestMethod]
        public async Task CompactThenUnpack_ArchiveAndDayFilesInTurn()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5, 6601.5);

            ToolRun compact = await this.RunAsync("compact", "-q");
            int dayFilesAfterCompaction = this.cache.DayFiles(this.cache.CbboDirectory).Length;
            ToolRun unpack = await this.RunAsync("unpack", "--schema", CacheFixture.Cbbo, "-q");

            Assert.AreEqual(ExitCode.Success, compact.ExitCode, compact.ToString());
            Assert.AreEqual(0, dayFilesAfterCompaction);
            Assert.AreEqual(ExitCode.Success, unpack.ExitCode, unpack.ToString());
            Assert.AreEqual(1, this.cache.DayFiles(this.cache.CbboDirectory).Length);
            StringAssert.Contains(unpack.Output, "1 day file(s) written");
        }

        [TestMethod]
        public async Task Compact_NothingToDo_SaysSo_AndNamesTheCache_NotZeroSizes()
        {
            ToolRun run = await this.RunAsync("compact", "-q");

            Assert.AreEqual(ExitCode.Success, run.ExitCode, run.ToString());
            StringAssert.StartsWith(run.Output, "Compaction of " + this.cache.Root);
            StringAssert.Contains(run.Output, "Nothing to compact: no day file to archive.");
            Assert.IsFalse(run.Output.Contains("0 B", StringComparison.Ordinal), run.Output);
            Assert.IsFalse(run.Output.Contains("group(s) compacted", StringComparison.Ordinal), run.Output);
        }

        [TestMethod]
        public async Task Compact_OnlyRecentDayFiles_SaysNothingWasCompacted_AndWhy()
        {
            this.cache.SaveCbbo(Call, DateTime.UtcNow.Date, 6600.5);

            ToolRun run = await this.RunAsync("compact", "--min-day-age-days", "7", "-q");

            Assert.AreEqual(ExitCode.Success, run.ExitCode, run.ToString());
            StringAssert.Contains(run.Output, "Nothing compacted.");
            StringAssert.Contains(run.Output, "1 day file(s) left as too recent");
            Assert.IsFalse(run.Output.Contains("Nothing to compact", StringComparison.Ordinal), "a run that held files back is not one with nothing to do");
        }

        [TestMethod]
        public async Task Compact_WithWork_SaysWhatTheSizesCover()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5, 6601.5);

            ToolRun run = await this.RunAsync("compact", "-q");

            Assert.AreEqual(ExitCode.Success, run.ExitCode, run.ToString());
            StringAssert.Contains(run.Output, "1 group(s) compacted");
            StringAssert.Contains(run.Output, "the files replaced took ");
            StringAssert.Contains(run.Output, "; the files written take ");
            Assert.IsFalse(run.Output.Contains("  size ", StringComparison.Ordinal), run.Output);
        }

        [TestMethod]
        public async Task Compact_DayFileMatchingTheArchive_IsReportedDeleted_NotNothingToDo()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5, 6601.5);
            ToolRun first = await this.RunAsync("compact", "-q");
            this.cache.SaveCbbo(Call, Day, 6600.5, 6601.5);

            ToolRun run = await this.RunAsync("compact", "-q");

            Assert.AreEqual(ExitCode.Success, first.ExitCode, first.ToString());
            Assert.AreEqual(ExitCode.Success, run.ExitCode, run.ToString());
            Assert.AreEqual(0, this.cache.DayFiles(this.cache.CbboDirectory).Length, "the day file the archive already serves is deleted");
            Assert.IsFalse(run.Output.Contains("Nothing", StringComparison.Ordinal), run.Output);
            StringAssert.Contains(run.Output, "1 deleted");
            StringAssert.Contains(run.Output, "1 day file(s) that held what the archive serves");
        }

        [TestMethod]
        public async Task Compact_OnlyUnreadableDayFiles_SaysNothingWasCompacted_AndNamesThem()
        {
            string path = this.cache.WriteUnreadableCbbo(Call, Day);

            ToolRun run = await this.RunAsync("compact", "-q");

            Assert.AreEqual(ExitCode.PartlyFailed, run.ExitCode, run.ToString());
            StringAssert.Contains(run.Output, "Nothing compacted.");
            StringAssert.Contains(run.Output, Path.GetFileName(path));
        }

        [TestMethod]
        public async Task Unpack_NothingInScope_SaysSo_AndNamesTheCache()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5);

            ToolRun run = await this.RunAsync("unpack", "-q");

            Assert.AreEqual(ExitCode.Success, run.ExitCode, run.ToString());
            StringAssert.StartsWith(run.Output, "Unpack of " + this.cache.Root);
            StringAssert.Contains(run.Output, "Nothing to unpack: no archive file to unpack in scope.");
            Assert.IsFalse(run.Output.Contains("group-month(s) unpacked", StringComparison.Ordinal), run.Output);
        }

        [TestMethod]
        public async Task BackupRestoreAndVerify_NameTheCache()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5);

            ToolRun verify = await this.RunAsync("verify", "-q");
            ToolRun backup = await this.RunAsync("backup", "--backup-folder", this.BackupFolder, "-q");
            ToolRun restore = await this.RunAsync("restore", "latest", "--cache-root", this.cache.Root, "--backup-folder", this.BackupFolder, "--yes", "-q");

            StringAssert.StartsWith(verify.Output, "Verify of " + this.cache.Root, verify.ToString());
            StringAssert.Contains(backup.Output, " of " + this.cache.Root + ":", backup.ToString());
            StringAssert.Contains(restore.Output, " into " + this.cache.Root, restore.ToString());
            string root = this.cache.Root.TrimEnd(Path.DirectorySeparatorChar);
            Assert.IsFalse(Directory.Exists(root + ".backup-staging"), "the backup's staging folder, which it created, is gone");
            Assert.IsFalse(Directory.Exists(root + ".restore-staging"), "the restore's staging folder, which it created, is gone");
        }

        [TestMethod]
        public async Task Unpack_MonthNotAMonth_IsAUsageError()
        {
            ToolRun run = await this.RunAsync("unpack", "--first-month", "2026-13");

            Assert.AreEqual(ExitCode.Usage, run.ExitCode, run.ToString());
            StringAssert.Contains(run.Error, "yyyy-MM");
        }

        [TestMethod]
        public async Task BackupThenRestore_PutsTheCacheBack()
        {
            string path = this.cache.SaveCbbo(Call, Day, 6600.5);
            ToolRun backup = await this.RunAsync("backup", "--backup-folder", this.BackupFolder, "--json", "-q");
            File.Delete(path);

            ToolRun restore = await this.RunAsync("restore", "latest", "--cache-root", this.cache.Root, "--backup-folder", this.BackupFolder, "--yes", "-q");

            Assert.AreEqual(ExitCode.Success, backup.ExitCode, backup.ToString());
            Assert.AreEqual(ExitCode.Success, restore.ExitCode, restore.ToString());
            Assert.IsTrue(File.Exists(path));
            using(JsonDocument report = JsonDocument.Parse(backup.Output))
            {
                StringAssert.Contains(restore.Output, report.RootElement.GetProperty("Name").GetString());
            }
        }

        [TestMethod]
        public async Task Backup_MaxTarSize_SplitsTheBackupIntoPartsThatRestore()
        {
            string path = this.cache.SaveCbbo(Call, Day, 6600.5);

            // three files of 700 KiB, too many for one part of 1 MiB together
            for(int file = 0; file < 3; ++file)
            {
                string largePath = Path.Combine(this.cache.Root, "XNAS.ITCH", "trades", "2026", "10", Invariant($"Large{file}.bin"));
                Directory.CreateDirectory(Path.GetDirectoryName(largePath));
                File.WriteAllBytes(largePath, Enumerable.Range(0, 700 * 1024).Select(i => (byte)(i * (file + 1))).ToArray());
            }

            ToolRun backup = await this.RunAsync("backup", "--backup-folder", this.BackupFolder, "--max-tar-size", "1M", "-q");
            ToolRun info = await this.RunAsync("info", "--backup-folder", this.BackupFolder, "-q");
            File.Delete(path);
            ToolRun restore = await this.RunAsync("restore", "latest", "--cache-root", this.cache.Root, "--backup-folder", this.BackupFolder, "--yes", "-q");

            Assert.AreEqual(ExitCode.Success, backup.ExitCode, backup.ToString());
            StringAssert.Contains(backup.Output, "split into ", backup.ToString());
            string[] tars = Directory.GetFiles(this.BackupFolder, "*.tar");
            Assert.IsTrue(tars.Length > 1, string.Join(", ", tars));
            Assert.IsTrue(tars.All(tar => new FileInfo(tar).Length <= 1024 * 1024), "every part under the limit");
            StringAssert.Contains(info.Output, Invariant($" in {tars.Length} parts"), info.ToString());
            Assert.AreEqual(ExitCode.Success, restore.ExitCode, restore.ToString());
            Assert.IsTrue(File.Exists(path));
        }

        [TestMethod]
        [DataRow("4X")]
        [DataRow("G")]
        [DataRow("1.5G")]
        [DataRow("104857600", DisplayName = "bytes without a unit")]
        [DataRow("8K")]
        [DataRow("1T")]
        [DataRow("99M", DisplayName = "less than the 100M floor")]
        [DataRow("99999999999G")]
        public async Task Backup_MaxTarSizeNotASize_IsAUsageError(string size)
        {
            this.cache.SaveCbbo(Call, Day, 6600.5);

            ToolRun run = await ToolRun.RunAsync(this.cache.Root, new[] { "backup", "--backup-folder", this.BackupFolder, "--max-tar-size", size, "-q" }, minMaxTarBytes: 100L << 20);

            Assert.AreEqual(ExitCode.Usage, run.ExitCode, run.ToString());
            StringAssert.Contains(run.Error, "--max-tar-size");
            Assert.IsFalse(Directory.Exists(this.BackupFolder));
        }

        [TestMethod]
        public async Task Backup_MaxTarSizeAtTheFloor_BacksUpInOneTar()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5);

            ToolRun run = await ToolRun.RunAsync(this.cache.Root, new[] { "backup", "--backup-folder", this.BackupFolder, "--max-tar-size", "100m", "-q" }, minMaxTarBytes: 100L << 20);

            Assert.AreEqual(ExitCode.Success, run.ExitCode, run.ToString());
            Assert.AreEqual(1, Directory.GetFiles(this.BackupFolder, "*.tar").Length);
            Assert.AreEqual(100L << 20, new ToolContext().MinMaxTarBytes, "the tool's own floor");
        }

        [TestMethod]
        public async Task Restore_NoYesAndNoConsole_IsAUsageError_AndChangesNothing()
        {
            await this.BackUpAsync();

            ToolRun run = await this.RunAsync("restore", "latest", "--cache-root", this.cache.Root, "--backup-folder", this.BackupFolder);

            Assert.AreEqual(ExitCode.Usage, run.ExitCode, run.ToString());
            StringAssert.Contains(run.Error, "--yes");
            Assert.IsFalse(File.Exists(Path.Combine(this.cache.Root, CacheRestoreMarker.FileName)));
        }

        [TestMethod]
        public async Task Restore_AnswerOtherThanYes_IsRefused()
        {
            await this.BackUpAsync();

            ToolRun run = await ToolRun.RunAsync(this.cache.Root, new[] { "restore", "latest", "--cache-root", this.cache.Root, "--backup-folder", this.BackupFolder }, typed: "no\n");

            Assert.AreEqual(ExitCode.Refused, run.ExitCode, run.ToString());
            StringAssert.Contains(run.Error, "Type yes to restore");
        }

        [TestMethod]
        public async Task Restore_InUseFileOrProcess_IsRefused()
        {
            await this.BackUpAsync();
            string lockFile = Path.Combine(this.cache.Folder, "service.lock");
            File.WriteAllText(lockFile, string.Empty);

            ToolRun byFile = await this.RunAsync("restore", "latest", "--cache-root", this.cache.Root, "--backup-folder", this.BackupFolder, "--yes", "--in-use-file", lockFile, "-q");
            ToolRun byProcess = await this.RunAsync("restore", "latest", "--cache-root", this.cache.Root, "--backup-folder", this.BackupFolder, "--yes", "--in-use-process", "running-service", "-q");

            Assert.AreEqual(ExitCode.Refused, byFile.ExitCode, byFile.ToString());
            StringAssert.Contains(byFile.Error, lockFile);
            Assert.AreEqual(ExitCode.Refused, byProcess.ExitCode, byProcess.ToString());
            StringAssert.Contains(byProcess.Error, "running-service");
        }

        [TestMethod]
        public async Task Restore_NoBackups_IsAUsageError()
        {
            Directory.CreateDirectory(this.BackupFolder);

            ToolRun run = await this.RunAsync("restore", "latest", "--cache-root", this.cache.Root, "--backup-folder", this.BackupFolder, "--yes");

            Assert.AreEqual(ExitCode.Usage, run.ExitCode, run.ToString());
            StringAssert.Contains(run.Error, "holds no backup");
        }

        [TestMethod]
        public async Task Export_WritesParquetFiles()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5);
            string exportFolder = Path.Combine(this.cache.Folder, "Export");

            ToolRun run = await this.RunAsync("export", "parquet", "-o", exportFolder, "--label", "test", "--output-mode", "Fixed", "-q");

            Assert.AreEqual(ExitCode.Success, run.ExitCode, run.ToString());
            Assert.IsTrue(Directory.GetFiles(Path.Combine(exportFolder, "test"), "*.parquet", SearchOption.AllDirectories).Length > 0);
        }

        [TestMethod]
        public async Task Show_JsonLines_OneARecord_InDatabentosFieldNames()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5, 6601.5, 6602.5);

            ToolRun run = await this.RunAsync("show", CacheFixture.Opra, CacheFixture.Cbbo, Call, "2026-10-16");

            Assert.AreEqual(ExitCode.Success, run.ExitCode, run.ToString());
            string[] lines = run.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.AreEqual(3, lines.Length);
            using(JsonDocument record = JsonDocument.Parse(lines[1]))
            {
                Assert.AreEqual(6601.5, record.RootElement.GetProperty("price").GetDouble());
                Assert.AreEqual("2026-10-16T13:31:00Z", record.RootElement.GetProperty("hd").GetProperty("ts_event").GetString());
                Assert.AreEqual(6602.0, record.RootElement.GetProperty("levels")[0].GetProperty("ask_px").GetDouble());
                Assert.IsFalse(record.RootElement.TryGetProperty("symbol", out _), "a symbol only with --map-symbols");
                Assert.IsFalse(record.RootElement.TryGetProperty("ts_out", out _));
            }
        }

        [TestMethod]
        public async Task Show_FromTheArchive_ReadsItAsTheClientDoes()
        {
            this.cache.WriteCbboFile(ArchiveTestRecords.BuiltUtc, 0, DatabentoCacheVerifierTests.CbboArchiveDay(Put, Day, 4));

            ToolRun run = await this.RunAsync("show", CacheFixture.Opra, CacheFixture.Cbbo, Put, "2026-10-16", "--map-symbols");

            Assert.AreEqual(ExitCode.Success, run.ExitCode, run.ToString());
            string[] lines = run.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.AreEqual(4, lines.Length);
            StringAssert.Contains(lines[0], "\"symbol\":\"" + Put + "\"");
        }

        [TestMethod]
        public async Task Show_Csv_HeaderAsDbnNamesTheColumns_AndLimit()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5, 6601.5, 6602.5);

            ToolRun run = await this.RunAsync("show", CacheFixture.Opra, CacheFixture.Cbbo, Call, "2026-10-16", "2026-10-16", "--csv", "--limit", "2");

            Assert.AreEqual(ExitCode.Success, run.ExitCode, run.ToString());
            string[] lines = run.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.TrimEnd('\r')).ToArray();
            Assert.AreEqual(3, lines.Length);
            string[] columns = lines[0].Split(',');
            CollectionAssert.IsSubsetOf(new[] { "ts_event", "rtype", "instrument_id", "ts_recv", "price", "bid_px_00", "ask_px_00", "bid_sz_00" }, columns);
            Assert.AreEqual("6600.5", lines[1].Split(',')[Array.IndexOf(columns, "price")]);
        }

        [TestMethod]
        public async Task Show_DayNotCached_ExitsNotCached_AndNamesTheDay()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5);

            ToolRun run = await this.RunAsync("show", CacheFixture.Opra, CacheFixture.Cbbo, Call, "2026-10-16", "2026-10-17");

            Assert.AreEqual(ExitCode.NotCached, run.ExitCode, run.ToString());
            StringAssert.Contains(run.Error, "2026-10-17");
            Assert.AreEqual(string.Empty, run.Output);
        }

        [TestMethod]
        public async Task Show_BadArguments_AreUsageErrors()
        {
            ToolRun unknownSchema = await this.RunAsync("show", CacheFixture.Opra, "mbo", Call, "2026-10-16");
            ToolRun bothFormats = await this.RunAsync("show", CacheFixture.Opra, CacheFixture.Cbbo, Call, "2026-10-16", "--json", "--csv");
            ToolRun backwards = await this.RunAsync("show", CacheFixture.Opra, CacheFixture.Cbbo, Call, "2026-10-16", "2026-10-15");
            ToolRun notADay = await this.RunAsync("show", CacheFixture.Opra, CacheFixture.Cbbo, Call, "16/10/2026");

            Assert.AreEqual(ExitCode.Usage, unknownSchema.ExitCode, unknownSchema.ToString());
            Assert.AreEqual(ExitCode.Usage, bothFormats.ExitCode, bothFormats.ToString());
            Assert.AreEqual(ExitCode.Usage, backwards.ExitCode, backwards.ToString());
            Assert.AreEqual(ExitCode.Usage, notADay.ExitCode, notADay.ToString());
        }

        [TestMethod]
        public async Task Show_OutputFile_IsKeptUnlessForced()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5);
            string outputPath = Path.Combine(this.cache.Folder, "records.jsonl");
            File.WriteAllText(outputPath, "kept");

            ToolRun kept = await this.RunAsync("show", CacheFixture.Opra, CacheFixture.Cbbo, Call, "2026-10-16", "-o", outputPath);
            string keptText = File.ReadAllText(outputPath);
            ToolRun forced = await this.RunAsync("show", CacheFixture.Opra, CacheFixture.Cbbo, Call, "2026-10-16", "-o", outputPath, "--force");

            Assert.AreEqual(ExitCode.Usage, kept.ExitCode, kept.ToString());
            StringAssert.Contains(kept.Error, "--force");
            Assert.AreEqual("kept", keptText);
            Assert.AreEqual(ExitCode.Success, forced.ExitCode, forced.ToString());
            StringAssert.StartsWith(File.ReadAllText(outputPath), "{\"hd\":");
        }

        [TestMethod]
        public async Task ExportDbn_DayFileAndArchiveDays_ReadBackAsDbnZst_WithTheirSymbol()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5, 6601.5);
            this.cache.WriteCbboFile(ArchiveTestRecords.BuiltUtc, 0, DatabentoCacheVerifierTests.CbboArchiveDay(Call, Day.AddDays(1), 3));
            string outputPath = Path.Combine(this.cache.Folder, "call.dbn.zst");

            ToolRun run = await this.RunAsync("export", "dbn", CacheFixture.Opra, CacheFixture.Cbbo, Call, "2026-10-16", "2026-10-17", "-o", outputPath);

            Assert.AreEqual(ExitCode.Success, run.ExitCode, run.ToString());
            StringAssert.Contains(run.Output, "5 record(s) written");
            using(FileStream fileStream = File.OpenRead(outputPath))
            using(ZstdSharp.DecompressionStream dbnStream = new(fileStream))
            {
                DataModel.Dbn.CbboRecordDbn[] records = DbnReader.ReadCbbo(dbnStream).ToArray();
                Assert.AreEqual(5, records.Length);
                Assert.AreEqual(6600.5, records[0].Price);
                Assert.IsTrue(records.All(record => record.Symbol == Call), "the reader maps each record's symbol from the file's metadata");
                Assert.AreEqual(new DateTime(2026, 10, 17, 13, 32, 0, DateTimeKind.Utc), records[4].TsEventUtc);
            }
        }

        [TestMethod]
        [DataRow(Schema.Tbbo, "price", "512.25")]
        [DataRow(Schema.Imbalance, "ref_price", "512.25")]
        [DataRow(Schema.Status, "is_quoting", "~")]
        public async Task Show_TbboImbalanceOrStatus_WritesEachRecordInDatabentosFieldNames(string schema, string field, string expected)
        {
            this.cache.SaveDayFile(Datasets.XnasItch, schema, Stock, Day, StockRecords(schema));

            ToolRun run = await this.RunAsync("show", Datasets.XnasItch, schema, Stock, "2026-10-16");

            Assert.AreEqual(ExitCode.Success, run.ExitCode, run.ToString());
            string[] lines = run.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.AreEqual(2, lines.Length);
            using(JsonDocument record = JsonDocument.Parse(lines[0]))
            {
                JsonElement value = record.RootElement.GetProperty(field);
                Assert.AreEqual(expected, value.ValueKind == JsonValueKind.Number ? Invariant($"{value.GetDouble()}") : value.GetString());
            }
        }

        [TestMethod]
        [DataRow(Schema.Tbbo, "bid_px_00", "512.2")]
        [DataRow(Schema.Imbalance, "paired_qty", "1500")]
        [DataRow(Schema.Status, "is_quoting", "~")]
        public async Task Show_Csv_TbboImbalanceOrStatus_HeaderNamesTheirColumns(string schema, string column, string expected)
        {
            this.cache.SaveDayFile(Datasets.XnasItch, schema, Stock, Day, StockRecords(schema));

            ToolRun run = await this.RunAsync("show", Datasets.XnasItch, schema, Stock, "2026-10-16", "--csv");

            Assert.AreEqual(ExitCode.Success, run.ExitCode, run.ToString());
            string[] lines = run.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.TrimEnd('\r')).ToArray();
            Assert.AreEqual(3, lines.Length);
            string[] columns = lines[0].Split(',');
            Assert.AreEqual(expected, lines[1].Split(',')[Array.IndexOf(columns, column)]);
        }

        [TestMethod]
        [DataRow(Schema.Tbbo, DataModel.Dbn.DbnSchema.Tbbo)]
        [DataRow(Schema.Imbalance, DataModel.Dbn.DbnSchema.Imbalance)]
        [DataRow(Schema.Status, DataModel.Dbn.DbnSchema.Status)]
        public async Task ExportDbn_TbboImbalanceOrStatus_ReadsBackAsTheRecordsCached_UnderTheirSchema(string schema, DataModel.Dbn.DbnSchema dbnSchema)
        {
            IRecord[] cached = StockRecords(schema);
            this.cache.SaveDayFile(Datasets.XnasItch, schema, Stock, Day, cached);
            string outputPath = Path.Combine(this.cache.Folder, "stock.dbn.zst");

            ToolRun run = await this.RunAsync("export", "dbn", Datasets.XnasItch, schema, Stock, "2026-10-16", "-o", outputPath);

            Assert.AreEqual(ExitCode.Success, run.ExitCode, run.ToString());
            StringAssert.Contains(run.Output, "2 record(s) written");
            using(FileStream fileStream = File.OpenRead(outputPath))
            using(ZstdSharp.DecompressionStream dbnStream = new(fileStream))
            using(BinaryReader reader = new(dbnStream))
            {
                Assert.AreEqual(dbnSchema, DataModel.Dbn.DbnMetadata.ReadFromBinaryReader(reader).Schema);
            }

            using(FileStream fileStream = File.OpenRead(outputPath))
            using(ZstdSharp.DecompressionStream dbnStream = new(fileStream))
            {
                switch(schema)
                {
                    case Schema.Tbbo:
                        ArchiveTestRecords.AssertSameValues(cached.Cast<ITbboRecord>().ToArray(), DbnReader.ReadTbbo(dbnStream).ToArray<ITbboRecord>(), Stock);
                        break;
                    case Schema.Imbalance:
                        ArchiveTestRecords.AssertSameValues(cached.Cast<IImbalanceRecord>().ToArray(), DbnReader.ReadImbalance(dbnStream).ToArray<IImbalanceRecord>(), Stock);
                        break;
                    default:
                        ArchiveTestRecords.AssertSameValues(cached.Cast<IStatusRecord>().ToArray(), DbnReader.ReadStatus(dbnStream).ToArray<IStatusRecord>(), Stock);
                        break;
                }
            }
        }

        [TestMethod]
        public async Task ExportDbn_NameNotEndingInZst_WritesPlainDbn_AndKeepsAFileUnlessForced()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5);
            string outputPath = Path.Combine(this.cache.Folder, "call.dbn");
            File.WriteAllText(outputPath, "kept");

            ToolRun kept = await this.RunAsync("export", "dbn", CacheFixture.Opra, CacheFixture.Cbbo, Call, "2026-10-16", "-o", outputPath);
            ToolRun forced = await this.RunAsync("export", "dbn", CacheFixture.Opra, CacheFixture.Cbbo, Call, "2026-10-16", "-o", outputPath, "-f");

            Assert.AreEqual(ExitCode.Usage, kept.ExitCode, kept.ToString());
            Assert.AreEqual(ExitCode.Success, forced.ExitCode, forced.ToString());
            using(FileStream dbnStream = File.OpenRead(outputPath))
            {
                Assert.AreEqual(1, DbnReader.ReadCbbo(dbnStream).Count());
            }
        }

        [TestMethod]
        public async Task ExportDbn_DayNotCached_ExitsNotCached_AndWritesNoFile()
        {
            string outputPath = Path.Combine(this.cache.Folder, "none.dbn.zst");

            ToolRun run = await this.RunAsync("export", "dbn", CacheFixture.Opra, CacheFixture.Cbbo, Call, "2026-10-16", "-o", outputPath);

            Assert.AreEqual(ExitCode.NotCached, run.ExitCode, run.ToString());
            Assert.IsFalse(File.Exists(outputPath));
        }

        [TestMethod]
        public async Task Restore_CacheFoundFromTheCurrentFolder_IsAUsageError_ItMustBeNamed()
        {
            await this.BackUpAsync();

            ToolRun run = await this.RunAsync("restore", "latest", "--backup-folder", this.BackupFolder, "--yes");

            Assert.AreEqual(ExitCode.Usage, run.ExitCode, run.ToString());
            StringAssert.Contains(run.Error, "--cache-root");
            Assert.IsFalse(File.Exists(Path.Combine(this.cache.Root, CacheRestoreMarker.FileName)));
        }

        [TestMethod]
        public async Task ExportDbn_InstrumentIdChangingBetweenDays_MapsEachOverItsOwnDays()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5);
            this.cache.SaveDayFile(CacheFixture.Opra, CacheFixture.Cbbo, Call, Day.AddDays(1), WithInstrumentId(CacheFixture.CbboRecord(Day.AddDays(1), 6601.5, 0), 7654321));
            string outputPath = Path.Combine(this.cache.Folder, "call.dbn");

            ToolRun run = await this.RunAsync("export", "dbn", CacheFixture.Opra, CacheFixture.Cbbo, Call, "2026-10-16", "2026-10-17", "-o", outputPath);

            Assert.AreEqual(ExitCode.Success, run.ExitCode, run.ToString());
            using(FileStream dbnStream = File.OpenRead(outputPath))
            using(BinaryReader reader = new(dbnStream))
            {
                DataModel.Dbn.DbnMetadata metadata = DataModel.Dbn.DbnMetadata.ReadFromBinaryReader(reader);
                string[] intervals = metadata.Mappings.Single().Intervals.Select(interval => Invariant($"{interval.Symbol} {interval.StartDate}-{interval.EndDate}")).ToArray();
                CollectionAssert.AreEqual(new[] { "1234567 20261016-20261017", "7654321 20261017-20261018" }, intervals);
            }
        }

        [TestMethod]
        public async Task Verify_NothingInScope_Warns()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5);

            ToolRun run = await this.RunAsync("verify", "--dataset", "NO.SUCH", "-q");

            Assert.AreEqual(ExitCode.Success, run.ExitCode, run.ToString());
            StringAssert.Contains(run.Error, "Nothing was in scope");
        }

        private static DataModel.Json.CbboRecordJson WithInstrumentId(DataModel.Json.CbboRecordJson record, uint instrumentId)
        {
            record.Header.InstrumentId = instrumentId;
            return record;
        }

        // two records of a stock's day on a single-venue feed, a status record's quoting flag not available
        private static IRecord[] StockRecords(string schema)
        {
            DateTime first = Day.AddHours(13).AddMinutes(30);
            return Enumerable.Range(0, 2).Select(i => StockRecord(schema, first.AddMinutes(i), i)).ToArray();
        }

        private static IRecord StockRecord(string schema, DateTime receivedUtc, int index)
        {
            return schema switch
            {
                Schema.Tbbo => new DataModel.Dbn.TbboRecordDbn
                {
                    RecordType = RType.Mbp1,
                    PublisherId = 2,
                    InstrumentId = 15144,
                    TsEventUtc = receivedUtc.AddTicks(-10),
                    TsReceivedUtc = receivedUtc,
                    Price = 512.25 + index,
                    Size = 100,
                    Action = OrderBookAction.Trade,
                    Side = TradeAggressor.Buyer,
                    Sequence = 7 + (uint)index,
                    Level = new DataModel.Dbn.Mbp1LevelDbn { BidPrice = 512.2, AskPrice = 512.3, BidSize = 5, AskSize = 7, BidCount = 1, AskCount = 2 },
                },
                Schema.Imbalance => new DataModel.Dbn.ImbalanceRecordDbn
                {
                    RecordType = RType.Imbalance,
                    PublisherId = 2,
                    InstrumentId = 15144,
                    TsEventUtc = receivedUtc.AddTicks(-10),
                    TsReceivedUtc = receivedUtc,
                    RefPrice = 512.25 + index,
                    PairedQty = 1500,
                    Side = 'B',
                },
                _ => new DataModel.Dbn.StatusRecordDbn
                {
                    RecordType = RType.Status,
                    PublisherId = 2,
                    InstrumentId = 15144,
                    TsEventUtc = receivedUtc.AddTicks(-10),
                    TsReceivedUtc = receivedUtc,
                    Action = 7,
                    IsTrading = true,
                    IsQuoting = null,
                    IsShortSellRestricted = false,
                },
            };
        }

        private Task<ToolRun> RunAsync(params string[] args)
        {
            return ToolRun.RunAsync(this.cache.Root, args);
        }

        private async Task BackUpAsync()
        {
            this.cache.SaveCbbo(Call, Day, 6600.5);
            ToolRun backup = await this.RunAsync("backup", "--backup-folder", this.BackupFolder, "-q");
            Assert.AreEqual(ExitCode.Success, backup.ExitCode, backup.ToString());
        }
    }
}
