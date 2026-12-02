using System;
using System.ComponentModel;
using System.Reflection;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests
{
    /// <summary>
    /// Each options class's public <c>TimeProvider</c> is obsolete and hidden, removed from the public API in 2.0.0, and until then sets
    /// the internal clock the package reads.
    /// </summary>
    [TestClass]
    public sealed class ObsoleteTimeProviderTests
    {
        [TestMethod]
        [DataRow(typeof(CachedDatabentoClientOptions))]
        [DataRow(typeof(ArchiveCompactorOptions))]
        [DataRow(typeof(CacheExportOptions))]
        [DataRow(typeof(CacheBackupOptions))]
        [DataRow(typeof(CacheRestoreOptions))]
        public void TimeProvider_IsObsoleteHiddenAndSetsTheClock(Type optionsType)
        {
            object options = Activator.CreateInstance(optionsType);
            PropertyInfo timeProvider = optionsType.GetProperty("TimeProvider", BindingFlags.Instance | BindingFlags.Public);
            PropertyInfo clock = optionsType.GetProperty("Clock", BindingFlags.Instance | BindingFlags.NonPublic);

            Assert.IsTrue(Attribute.IsDefined(timeProvider, typeof(ObsoleteAttribute)));
            Assert.AreEqual(EditorBrowsableState.Never, timeProvider.GetCustomAttribute<EditorBrowsableAttribute>().State);
            Assert.AreSame(TimeProvider.System, clock.GetValue(options), "the system's by default");

            FakeTimeProvider fake = new(new DateTime(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc));
            timeProvider.SetValue(options, fake);

            Assert.AreSame(fake, clock.GetValue(options));
            Assert.AreSame(fake, timeProvider.GetValue(options));
        }
    }
}
