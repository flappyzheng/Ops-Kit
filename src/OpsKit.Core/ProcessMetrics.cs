using System;
using System.Diagnostics;

namespace OpsKit
{
    public sealed class ProcessMetricsSnapshot
    {
        public int Pid { get; set; }

        public double UptimeSeconds { get; set; }

        public double CpuPercent { get; set; }

        public double WorkingSetMb { get; set; }

        public double PrivateMemoryMb { get; set; }

        public double GcHeapMb { get; set; }

        public int ThreadCount { get; set; }

        public int ProcessorCount { get; set; }
    }

    /// <summary>
    /// 本机进程指标：CPU%、工作集/私有内存、GC 堆、线程数、运行时长。
    /// CPU% 按两次采样之间的进程 CPU 时间 / 墙钟时间 / 核数计算（首次调用为 0）。
    /// </summary>
    public static class ProcessMetrics
    {
        static readonly object Sync = new object();
        static readonly DateTime StartedAt = DateTime.UtcNow;
        static long _lastTimestamp;
        static TimeSpan _lastCpu;

        public static ProcessMetricsSnapshot Snapshot()
        {
            double cpuPercent;
            double workingSetMb;
            double privateMb;
            double gcHeapMb;
            int threads;
            var processors = Environment.ProcessorCount;

            int pid;
            lock (Sync)
            {
                using var process = Process.GetCurrentProcess();
                pid = process.Id;
                var timestamp = Stopwatch.GetTimestamp();
                var cpu = process.TotalProcessorTime;

                cpuPercent = 0;
                if (_lastTimestamp != 0)
                {
                    var wallSeconds = (timestamp - _lastTimestamp) / (double)Stopwatch.Frequency;
                    var cpuSeconds = (cpu - _lastCpu).TotalSeconds;
                    if (wallSeconds > 0.001 && cpuSeconds >= 0)
                    {
                        cpuPercent = Math.Clamp(cpuSeconds / wallSeconds * 100.0, 0, 100);
                    }
                }

                _lastTimestamp = timestamp;
                _lastCpu = cpu;

                workingSetMb = process.WorkingSet64 / 1024.0 / 1024.0;
                privateMb = process.PrivateMemorySize64 / 1024.0 / 1024.0;
                gcHeapMb = GC.GetTotalMemory(false) / 1024.0 / 1024.0;
                threads = process.Threads.Count;
            }

            return new ProcessMetricsSnapshot
            {
                Pid = pid,
                UptimeSeconds = Math.Round((DateTime.UtcNow - StartedAt).TotalSeconds, 1),
                CpuPercent = Math.Round(cpuPercent, 1),
                WorkingSetMb = Math.Round(workingSetMb, 1),
                PrivateMemoryMb = Math.Round(privateMb, 1),
                GcHeapMb = Math.Round(gcHeapMb, 1),
                ThreadCount = threads,
                ProcessorCount = processors,
            };
        }
    }
}
