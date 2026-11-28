using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// Samples this process's memory and CPU use while a step runs, for their peaks and average: the private bytes it has committed, and
    /// its working set, the part of its memory held in RAM
    /// </summary>
    internal sealed class ResourceSampler : IDisposable
    {
        private readonly Process process = Process.GetCurrentProcess();

        /// <summary>
        /// Lets one thread at a time refresh <see cref="process"/> and read it: the sampling timer, progress lines and <see cref="Stop"/>
        /// share it, and <see cref="Process"/> is not safe to use from several threads at once
        /// </summary>
        private readonly object gate = new();

        private readonly Stopwatch clock = Stopwatch.StartNew();

        private readonly TimeSpan startCpu;

        private readonly TimeSpan startPause;

        private readonly Timer timer;

        private long peakPrivateBytes;

        private long peakWorkingSetBytes;

        private bool disposed;

        public ResourceSampler()
        {
            this.process.Refresh();
            this.startCpu = this.process.TotalProcessorTime;
            this.startPause = GC.GetTotalPauseDuration();
            this.timer = new Timer(_ => this.Sample(), null, TimeSpan.Zero, TimeSpan.FromMilliseconds(500));
        }

        /// <summary>
        /// Gets the time since sampling started.
        /// </summary>
        public TimeSpan Elapsed => this.clock.Elapsed;

        /// <summary>
        /// Gets the highest private memory seen, bytes.
        /// </summary>
        public long PeakPrivateBytes => Interlocked.Read(ref this.peakPrivateBytes);

        /// <summary>
        /// Gets the highest working set seen, bytes.
        /// </summary>
        public long PeakWorkingSetBytes => Interlocked.Read(ref this.peakWorkingSetBytes);

        /// <summary>
        /// Gets the working set now, bytes, for progress lines
        /// </summary>
        public long CurrentWorkingSetBytes()
        {
            lock(this.gate)
            {
                if(this.disposed)
                {
                    return 0;
                }

                return this.ReadMemory().WorkingSetBytes;
            }
        }

        /// <summary>
        /// Gets the private memory now, bytes, for progress lines
        /// </summary>
        public long CurrentPrivateBytes()
        {
            lock(this.gate)
            {
                if(this.disposed)
                {
                    return 0;
                }

                return this.ReadMemory().PrivateBytes;
            }
        }

        /// <summary>
        /// Stops sampling and gives what was measured
        /// </summary>
        public ResourceUse Stop()
        {
            this.timer.Dispose();
            this.Sample();
            this.clock.Stop();
            TimeSpan cpu;
            lock(this.gate)
            {
                this.process.Refresh();
                cpu = this.process.TotalProcessorTime;
            }

            double cores = (cpu - this.startCpu).TotalSeconds / Math.Max(0.001, this.clock.Elapsed.TotalSeconds);
            return new ResourceUse
            {
                ElapsedSeconds = this.clock.Elapsed.TotalSeconds,
                PeakPrivateMemoryMB = this.PeakPrivateBytes / 1024.0 / 1024.0,
                PeakWorkingSetMB = this.PeakWorkingSetBytes / 1024.0 / 1024.0,
                AverageCoresBusy = cores,
                GcPausePercent = 100.0 * (GC.GetTotalPauseDuration() - this.startPause).TotalSeconds / Math.Max(0.001, this.clock.Elapsed.TotalSeconds),
            };
        }

        public void Dispose()
        {
            this.timer.Dispose();
            lock(this.gate)
            {
                if(!this.disposed)
                {
                    this.disposed = true;
                    this.process.Dispose();
                }
            }
        }

        private static void RaisePeak(ref long peak, long bytes)
        {
            long seen;
            do
            {
                seen = Interlocked.Read(ref peak);
            }
            while(bytes > seen && Interlocked.CompareExchange(ref peak, bytes, seen) != seen);
        }

        private void Sample()
        {
            lock(this.gate)
            {
                if(this.disposed)
                {
                    return;
                }

                (long privateBytes, long workingSetBytes) = this.ReadMemory();
                RaisePeak(ref this.peakPrivateBytes, privateBytes);
                RaisePeak(ref this.peakWorkingSetBytes, workingSetBytes);
            }
        }

        /// <summary>
        /// Reads the process's private bytes and working set. On Windows it asks for this process's counters alone: <see cref="Process.Refresh"/>
        /// takes a snapshot of every process on the machine, which a profile showed costing about a tenth of the app's CPU time at one
        /// sample every half second.
        /// </summary>
        private (long PrivateBytes, long WorkingSetBytes) ReadMemory()
        {
            if(OperatingSystem.IsWindows())
            {
                ProcessMemoryCounters counters = new() { Size = (uint)Marshal.SizeOf<ProcessMemoryCounters>() };
                if(GetProcessMemoryInfo(this.process.Handle, ref counters, counters.Size))
                {
                    return ((long)counters.PrivateUsage, (long)counters.WorkingSetSize);
                }
            }

            this.process.Refresh();
            return (this.process.PrivateMemorySize64, this.process.WorkingSet64);
        }

        [DllImport("psapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetProcessMemoryInfo(IntPtr process, ref ProcessMemoryCounters counters, uint size);

        /// <summary>
        /// PROCESS_MEMORY_COUNTERS_EX of the Windows API
        /// </summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessMemoryCounters
        {
            public uint Size;
            public uint PageFaultCount;
            public UIntPtr PeakWorkingSetSize;
            public UIntPtr WorkingSetSize;
            public UIntPtr QuotaPeakPagedPoolUsage;
            public UIntPtr QuotaPagedPoolUsage;
            public UIntPtr QuotaPeakNonPagedPoolUsage;
            public UIntPtr QuotaNonPagedPoolUsage;
            public UIntPtr PagefileUsage;
            public UIntPtr PeakPagefileUsage;
            public UIntPtr PrivateUsage;
        }
    }
}
