using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using Databento.CSharpApiClient.Caching.Logging;

using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests
{
    /// <summary>
    /// The names 1.10.0 marked obsolete are gone from the public API in 2.0.0, each replaced by the name its obsolete message gave.
    /// </summary>
    [TestClass]
    public sealed class RemovedPublicNamesTests
    {
        [TestMethod]
        [DataRow(typeof(CacheBackupReport), "DayFiles", "DayFileCount")]
        [DataRow(typeof(ArchiveCompactionProgress), "DayFiles", "DayFileCount")]
        [DataRow(typeof(BatchProgress), "Jobs", "JobCount")]
        [DataRow(typeof(BatchProgress), "Files", "FileCount")]
        [DataRow(typeof(EnsureCachedProgress), "SymbolDays", "SymbolDayCount")]
        [DataRow(typeof(EnsureCachedProgress), "FoundCached", "FoundCachedCount")]
        [DataRow(typeof(EnsureCachedProgress), "ToDownload", "ToDownloadCount")]
        [DataRow(typeof(EnsureCachedReport), "NotCached", "NotCachedSymbolDays")]
        [DataRow(typeof(ArchiveCompactionReport), "Suspects", "SuspectDayFiles")]
        [DataRow(typeof(ArchiveGroupFailure), "Group", "GroupDisplayName")]
        [DataRow(typeof(ArchiveDaySuspect), "ExpectedRecords", "ExpectedRecordCount")]
        [DataRow(typeof(SuspectDayFile), "ExpectedRecords", "ExpectedRecordCount")]
        [DataRow(typeof(CacheExportReport), "LeftOut", "LeftOutFiles")]
        [DataRow(typeof(CacheExportOptions), "Directory", "ParentDirectory")]
        [DataRow(typeof(CachedDatabentoClientOptions), "EmptyDays", "EmptyDayPolicy")]
        [DataRow(typeof(CachedDatabentoClientOptions), "ArchiveMemoryBudget", "ArchiveIndexMemoryBudget")]
        [DataRow(typeof(ArchiveCompactorOptions), "EmptyDays", "EmptyDayArchiving")]
        [DataRow(typeof(ExportLeftOutFile), "Path", "RelativePath")]
        [DataRow(typeof(ArchiveFileUnreadableEventArgs), "Path", "FilePath")]
        public void ObsoleteName_IsRemoved_AndItsReplacementIsPublic(Type type, string removed, string replacement)
        {
            Assert.IsNull(type.GetProperty(removed, BindingFlags.Instance | BindingFlags.Public), Invariant($"{type.Name}.{removed}"));
            Assert.IsNotNull(type.GetProperty(replacement, BindingFlags.Instance | BindingFlags.Public), Invariant($"{type.Name}.{replacement}"));
        }

        [TestMethod]
        [DataRow(typeof(CachedDatabentoClientOptions))]
        [DataRow(typeof(ArchiveCompactorOptions))]
        [DataRow(typeof(CacheExportOptions))]
        [DataRow(typeof(CacheBackupOptions))]
        [DataRow(typeof(CacheRestoreOptions))]
        public void TimeProvider_IsNotPublic_AndTheInternalClockDefaultsToTheSystems(Type optionsType)
        {
            object options = Activator.CreateInstance(optionsType);

            Assert.IsNull(optionsType.GetProperty("TimeProvider", BindingFlags.Instance | BindingFlags.Public));
            Assert.AreSame(TimeProvider.System, optionsType.GetProperty("Clock", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(options));
        }

        [TestMethod]
        public void CachedClientMethods_NameTheirTokenCancellationToken_AsTheInterfaceDoes()
        {
            string[] named = typeof(CachedDatabentoClient).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                .Where(method => method.GetParameters().Any(parameter => parameter.ParameterType == typeof(System.Threading.CancellationToken) && parameter.Name != "cancellationToken"))
                .Select(method => method.Name)
                .ToArray();

            Assert.AreEqual(0, named.Length, string.Join(", ", named));
        }

        [TestMethod]
        public void NotCachedException_NullSymbolDays_NamesThePublicParameter()
        {
            ConstructorInfo constructor = typeof(NotCachedException).GetConstructor(new[] { typeof(string), typeof(string), typeof(IEnumerable<KeyValuePair<string, DateTime>>) });

            Assert.AreEqual("missingSymbolDays", constructor.GetParameters()[2].Name);
            Assert.AreEqual("missingSymbolDays", Assert.ThrowsException<ArgumentNullException>(() => new NotCachedException("OPRA.PILLAR", "cbbo-1m", null)).ParamName);
        }

        [TestMethod]
        [DataRow("File")]
        [DataRow("Count")]
        [DataRow("Missing")]
        [DataRow("AlreadyCached")]
        [DataRow("LeftOut")]
        [DataRow("NewJobs")]
        [DataRow("Saved")]
        [DataRow("SavedEmpty")]
        [DataRow("Groups")]
        [DataRow("DayFiles")]
        [DataRow("SymbolDays")]
        [DataRow("GroupMonths")]
        [DataRow("SymbolsWithRecords")]
        [DataRow("SymbolCountWithRecords")]
        [DataRow("FailedGroups")]
        [DataRow("FilesLeft")]
        [DataRow("FilesWritten")]
        [DataRow("FilesLeftOut")]
        [DataRow("Attempts")]
        public void LogMessages_NameNoPropertyRenamedIn2_0_0(string property)
        {
            string[] messages = typeof(CacheLog).GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .Select(method => method.GetCustomAttribute<LoggerMessageAttribute>()?.Message)
                .Where(message => message != null)
                .ToArray();

            Assert.IsTrue(messages.Length >= 100, Invariant($"{messages.Length} messages"));
            CollectionAssert.AreEqual(
                Array.Empty<string>(),
                messages.Where(message => message.Contains("{" + property + "}", StringComparison.Ordinal) || message.Contains("{" + property + ":", StringComparison.Ordinal)).ToArray());
        }
    }
}
