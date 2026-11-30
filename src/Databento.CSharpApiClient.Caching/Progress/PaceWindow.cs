using System;
using System.Collections.Generic;

namespace Databento.CSharpApiClient.Caching.Progress
{
    /// <summary>
    /// Estimates a run's time left by its recent pace: the work done between the oldest and the newest of its last
    /// <see cref="DefaultSamples"/> samples, against the time between them. A run's pace changes as it goes (small groups first, the
    /// file cache warming, other work on the machine), so its average since the start says less about what is left than its last steps.
    /// The work is a throughput (bytes, symbol-days, groups), not a time per step, so steps that overlap, as groups compacted at once
    /// do, are not counted twice. The run's start is a point only for its first few samples: steps run at once are in flight at every
    /// later sample, so the pace is taken between samples, each with about as much in flight. Not thread-safe: its caller holds its own
    /// lock.
    /// </summary>
    internal sealed class PaceWindow
    {
        /// <summary>
        /// The samples the pace is taken over.
        /// </summary>
        public const int DefaultSamples = 200;

        /// <summary>
        /// The samples after which the run's start leaves the window: steps run at once are in flight at every sample but the start, so a
        /// pace measured from the start counts too little work done, and the estimate runs long until the start is out
        /// </summary>
        public const int SamplesBeforeStartLeaves = 4;

        private readonly Queue<(long Ticks, long Done)> samples = new();

        private readonly int capacity;

        private (long Ticks, long Done) newest;

        private bool holdsStart = true;

        /// <param name="capacity">The samples the pace is taken over</param>
        public PaceWindow(int capacity = DefaultSamples)
        {
            this.capacity = Math.Max(1, capacity);

            // the run's start is the first point, so the first steps' pace is the run's own
            this.samples.Enqueue((0, 0));
        }

        /// <summary>
        /// Forgets every point, the run's start included, so the pace is taken from the next one on: for a run whose earlier points
        /// counted its work otherwise, as before its first group finished, when no work in flight could be credited
        /// </summary>
        public void Restart()
        {
            this.samples.Clear();
            this.newest = default;
            this.holdsStart = false;
        }

        /// <summary>
        /// Adds a point of the run: the work done when the time elapsed was <paramref name="elapsed"/>
        /// </summary>
        public void Add(TimeSpan elapsed, long done)
        {
            this.newest = (elapsed.Ticks, done);
            this.samples.Enqueue(this.newest);
            if(this.holdsStart && this.samples.Count > SamplesBeforeStartLeaves)
            {
                // the pace between steps' ends, each with as much in flight, not since the start, with nothing in flight
                this.samples.Dequeue();
                this.holdsStart = false;
            }

            while(this.samples.Count > this.capacity)
            {
                this.samples.Dequeue();
                this.holdsStart = false;
            }
        }

        /// <summary>
        /// Gets the time the work left should take at the recent pace; <c>null</c> until some work is done, never negative
        /// </summary>
        /// <param name="done">The work done now</param>
        /// <param name="total">The work the run plans</param>
        public TimeSpan? Remaining(long done, long total)
        {
            if(done <= 0)
            {
                return null;
            }

            long left = Math.Max(0, total - done);
            if(this.samples.Count == 0)
            {
                return null;
            }

            (long Ticks, long Done) oldest = this.samples.Peek();
            long ticks = this.newest.Ticks - oldest.Ticks;
            long work = this.newest.Done - oldest.Done;
            if(ticks > 0 && work > 0)
            {
                return TimeSpan.FromTicks((long)((double)ticks * left / work));
            }

            // the window spans no time, as when its steps all ended at once: the run's own average, nothing left when no time was measured
            return this.newest.Done > 0 ? TimeSpan.FromTicks((long)((double)this.newest.Ticks * left / this.newest.Done)) : TimeSpan.Zero;
        }
    }
}
