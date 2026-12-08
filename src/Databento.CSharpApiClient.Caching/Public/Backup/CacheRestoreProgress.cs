using System;

namespace Databento.CSharpApiClient.Caching
{
    /// <summary>
    /// Where a restore is, told through <see cref="CacheRestoreOptions.Progress"/> as each step starts and about a thousand times while the backup is read.
    /// The run's bytes are the backup's tar as the store's stream gives it; <see cref="PercentDone"/> and <see cref="EstimatedRemaining"/> go by them when the stream tells its length,
    /// as <see cref="LocalDirectoryBackupStore"/>'s does. Moving the files in is a rename of each, so it is told once, as it starts.
    /// </summary>
    public sealed class CacheRestoreProgress
    {
        internal CacheRestoreProgress(CacheRestorePhase phase, long bytesDone, long? plannedBytes, TimeSpan elapsed, TimeSpan? estimatedRemaining)
        {
            this.Phase = phase;
            this.BytesDone = bytesDone;
            this.PlannedBytes = plannedBytes;
            this.EstimatedRemaining = estimatedRemaining;
            if(plannedBytes.HasValue)
            {
                this.PercentDone = Progress.ProgressMath.Percent(bytesDone, plannedBytes.Value);
            }

            this.Elapsed = elapsed;
        }

        /// <summary>
        /// Gets the step the restore is in.
        /// </summary>
        public CacheRestorePhase Phase { get; }

        /// <summary>
        /// Gets the bytes of the backup's tar read so far.
        /// </summary>
        public long BytesDone { get; }

        /// <summary>
        /// Gets the size of the backup's tar; <c>null</c> when the store's stream does not tell its length.
        /// </summary>
        public long? PlannedBytes { get; }

        /// <summary>
        /// Gets how much of the restore is done, from 0 to 100: <see cref="BytesDone"/> against <see cref="PlannedBytes"/>; <c>null</c> when the size is not known.
        /// It is 100 while the files are moved in.
        /// </summary>
        public double? PercentDone { get; }

        /// <summary>
        /// Gets the time the restore has spent since it started reading the backup.
        /// </summary>
        public TimeSpan Elapsed { get; }

        /// <summary>
        /// Gets the time reading the backup should still take, by its recent pace (its last 200 reports, or last two minutes when they took less, or since the start until then); <c>null</c>
        /// until a byte is read,
        /// or when the size is not known.
        /// </summary>
        public TimeSpan? EstimatedRemaining { get; }
    }
}
