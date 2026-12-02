using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Databento.CSharpApiClient.Caching.Cache;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Databento.CSharpApiClient.Caching.UnitTests.Cache
{
    /// <summary>
    /// An open refused because another handle holds the file is tried again a few times, then thrown; any other failure is thrown at once.
    /// </summary>
    [TestClass]
    public sealed class HeldFileRetryTests
    {
        private static readonly DateTime Now = new(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task RunAsync_HeldTwiceThenFree_OpensOnTheThirdTry(bool lockViolation)
        {
            FakeTimeProvider clock = new(Now);
            int tries = 0;

            int opened = await HeldFileRetry.RunAsync(() => ++tries <= 2 ? throw Held(lockViolation) : Task.FromResult(7), clock, CancellationToken.None);

            Assert.AreEqual(7, opened);
            Assert.AreEqual(3, tries);
            CollectionAssert.AreEqual(HeldFileRetry.RetryWaits.Take(2).ToArray(), clock.Waits.ToArray());
        }

        [TestMethod]
        public async Task RunAsync_HeldThroughEveryTry_ThrowsTheRefusalAfterTheLastWait()
        {
            FakeTimeProvider clock = new(Now);
            int tries = 0;

            IOException refused = await Assert.ThrowsExceptionAsync<IOException>(() => HeldFileRetry.RunAsync<int>(() =>
            {
                ++tries;
                throw Held(false);
            }, clock, CancellationToken.None));

            Assert.IsTrue(HeldFileRetry.IsSharingViolation(refused));
            Assert.AreEqual(HeldFileRetry.RetryWaits.Count + 1, tries);
            CollectionAssert.AreEqual(HeldFileRetry.RetryWaits.ToArray(), clock.Waits.ToArray());
            Assert.AreEqual(TimeSpan.FromMilliseconds(750), TimeSpan.FromTicks(HeldFileRetry.RetryWaits.Sum(wait => wait.Ticks)));
        }

        [TestMethod]
        public async Task RunAsync_CancelledDuringAWait_StopsWaiting()
        {
            using CancellationTokenSource cancellation = new();
            FakeTimeProvider clock = new(Now);
            int tries = 0;

            await Assert.ThrowsExceptionAsync<TaskCanceledException>(() => HeldFileRetry.RunAsync<int>(() =>
            {
                ++tries;
                cancellation.Cancel();
                throw Held(false);
            }, clock, cancellation.Token));

            Assert.AreEqual(1, tries);
        }

        [TestMethod]
        [DataRow("a disk error")]
        [DataRow("a file gone")]
        [DataRow("a folder gone")]
        [DataRow("another platform's code")]
        public async Task RunAsync_OtherFailure_IsThrownAtOnce(string failure)
        {
            FakeTimeProvider clock = new(Now);
            int tries = 0;
            IOException thrown = failure switch
            {
                "a disk error" => new IOException("The device is not ready."),
                "a file gone" => new FileNotFoundException("gone", "file"),
                "a folder gone" => new DirectoryNotFoundException("gone"),
                _ => new IOException("held elsewhere", OperatingSystem.IsWindows() ? 11 : unchecked((int)0x80070020)),
            };

            IOException caught = null;
            try
            {
                await HeldFileRetry.RunAsync<int>(() =>
                {
                    ++tries;
                    throw thrown;
                }, clock, CancellationToken.None);
            }
            catch(IOException ex)
            {
                caught = ex;
            }

            Assert.AreSame(thrown, caught);
            Assert.AreEqual(1, tries);
            Assert.AreEqual(0, clock.Waits.Count);
        }

        [TestMethod]
        public void IsSharingViolation_OpenOfAFileAnotherHandleSharesNothingOf_IsTrue()
        {
            string path = Path.Combine(Path.GetTempPath(), "HeldFileRetryTests_" + Guid.NewGuid().ToString("N"));
            File.WriteAllBytes(path, new byte[] { 1 });
            try
            {
                using(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    IOException refused = Assert.ThrowsException<IOException>(() => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete).Dispose());
                    Assert.IsTrue(HeldFileRetry.IsSharingViolation(refused), Invariant($"HResult {refused.HResult}: {refused}"));
                }
            }
            finally
            {
                File.Delete(path);
            }
        }

        /// <summary>
        /// Gets the refusal this platform gives an open or read of a file another handle holds
        /// </summary>
        private static IOException Held(bool lockViolation)
        {
            int hresult = OperatingSystem.IsWindows() ? unchecked((int)(lockViolation ? 0x80070021 : 0x80070020))
                : OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD() ? 35
                : 11;
            return new IOException("The process cannot access the file because it is being used by another process.", hresult);
        }
    }
}
