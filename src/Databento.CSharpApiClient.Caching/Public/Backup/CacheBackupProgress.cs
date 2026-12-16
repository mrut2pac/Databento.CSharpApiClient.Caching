using System;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// Where a backup is, told through <see cref="CacheBackupOptions.Progress"/> as each step starts and about a thousand times within each step that streams bytes.
    /// The run reads the cache's bytes twice: its files into the tar, or the parts of a split backup, then the tars back to check them, counted in proportion to the files they hold;
    /// <see cref="PercentDone"/> and <see cref="EstimatedRemaining"/> go by them. The store's put,
    /// <see cref="IBackupStore.PutAsync(string, System.Collections.Generic.IReadOnlyList{BackupPart}, System.Threading.CancellationToken)"/>, tells no progress,
    /// so <see cref="CacheBackupPhase.Storing"/> is told once, as it starts, and is not in the estimate.
    /// </summary>
    public sealed class CacheBackupProgress
    {
        internal CacheBackupProgress(CacheBackupPhase phase, long bytesDone, long plannedBytes, TimeSpan elapsed, TimeSpan? estimatedRemaining)
        {
            this.Phase = phase;
            this.BytesDone = bytesDone;
            this.PlannedBytes = plannedBytes;
            this.PercentDone = Progress.ProgressMath.Percent(bytesDone, plannedBytes);
            this.Elapsed = elapsed;
            this.EstimatedRemaining = estimatedRemaining;
        }

        /// <summary>
        /// Gets the step the backup is in.
        /// </summary>
        public CacheBackupPhase Phase { get; }

        /// <summary>
        /// Gets the bytes done so far: the cache's files written into the tar, then as much again in proportion as the tar is checked.
        /// </summary>
        public long BytesDone { get; }

        /// <summary>
        /// Gets the bytes the backup plans: twice the cache's files, once written into the tar and once checked. It is measured as the backup starts, then set to twice what the tar took,
        /// as files can change meanwhile.
        /// </summary>
        public long PlannedBytes { get; }

        /// <summary>
        /// Gets how much of the backup is done, from 0 to 100: <see cref="BytesDone"/> against <see cref="PlannedBytes"/>. It is 100 while the store takes the tar.
        /// </summary>
        public double PercentDone { get; }

        /// <summary>
        /// Gets the time the backup has spent since it started writing the tar.
        /// </summary>
        public TimeSpan Elapsed { get; }

        /// <summary>
        /// Gets the time the tar's writing and check should still take, by their recent pace (their last 200 reports, or last two minutes when they took less, or since the start until then);
        /// <c>null</c> until a byte is read.
        /// The store's time is not in it.
        /// </summary>
        public TimeSpan? EstimatedRemaining { get; }
    }
}
