using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;

namespace OpsKit
{
    /// <summary>
    /// HTTP 请求计数 + 自定义业务指标 + Prometheus 文本输出。
    /// 内置指标（前缀默认 opskit_，可改 <see cref="OpsKitOptions.MetricPrefix"/>）：
    /// server_info / server_uptime_seconds / server_lifecycle_state / server_ready /
    /// drain_total / drain_last_duration_seconds / drain_timeout_seconds / drain_deadline_unix /
    /// http_active_requests / http_requests_total / process_* / 以及 RegisterGauge 注册的业务 Gauge。
    /// </summary>
    public static class OpsMetrics
    {
        sealed class GaugeEntry
        {
            public string Name = string.Empty;
            public string Help = string.Empty;
            public Func<double?> Value = null!;
        }

        static readonly object Sync = new object();
        static readonly Dictionary<string, GaugeEntry> Gauges = new Dictionary<string, GaugeEntry>(StringComparer.Ordinal);
        static long _httpActive;
        static long _httpTotal;

        public static long HttpActiveRequests => Interlocked.Read(ref _httpActive);

        public static long HttpRequestsTotal => Interlocked.Read(ref _httpTotal);

        public static void BeginHttpRequest()
        {
            Interlocked.Increment(ref _httpActive);
            Interlocked.Increment(ref _httpTotal);
        }

        public static void EndHttpRequest()
        {
            if (Interlocked.Read(ref _httpActive) > 0) Interlocked.Decrement(ref _httpActive);
        }

        /// <summary>注册业务 Gauge（名字不含前缀，如 "lobby_sessions" → opskit_lobby_sessions）。返回 null 时输出 NaN。</summary>
        public static void RegisterGauge(string name, string help, Func<double?> value)
        {
            if (string.IsNullOrWhiteSpace(name) || value == null) throw new ArgumentException("name/value required");
            lock (Sync)
            {
                Gauges[name!.Trim()] = new GaugeEntry { Name = name!.Trim(), Help = help ?? string.Empty, Value = value };
            }
        }

        public static bool UnregisterGauge(string name)
        {
            lock (Sync) return Gauges.Remove(name);
        }

        public static void ResetForTests()
        {
            lock (Sync)
            {
                Gauges.Clear();
                Interlocked.Exchange(ref _httpActive, 0);
                Interlocked.Exchange(ref _httpTotal, 0);
            }
        }

        public static string RenderPrometheus()
        {
            var prefix = ServerLifecycle.Options.MetricPrefix ?? "opskit_";
            var sb = new StringBuilder(1024);
            var version = EscapeLabel(ServerLifecycle.Version);
            var instance = EscapeLabel(ServerLifecycle.InstanceId);

            AppendGauge(sb, prefix + "server_info", "Server build info", 1, $"version=\"{version}\",instance=\"{instance}\"");
            AppendGauge(sb, prefix + "server_uptime_seconds", "Process uptime in seconds", ServerLifecycle.UptimeSeconds);
            AppendGauge(sb, prefix + "server_lifecycle_state", "Current lifecycle phase", 1, $"state=\"{ServerLifecycle.Phase}\"");
            AppendGauge(sb, prefix + "server_ready", "Server readiness (1=ready)", ServerLifecycle.IsReady ? 1 : 0);
            AppendGauge(sb, prefix + "drain_total", "Number of drain attempts", ServerLifecycle.DrainCount);
            var lastDrainMs = ServerLifecycle.LastDrainDurationMs;
            AppendGauge(sb, prefix + "drain_last_duration_seconds", "Duration of the last drain in seconds", lastDrainMs < 0 ? double.NaN : lastDrainMs / 1000.0);
            AppendGauge(sb, prefix + "drain_timeout_seconds", "Timeout of the current/last drain in seconds", ServerLifecycle.Timeout.TotalSeconds);
            AppendGauge(sb, prefix + "drain_deadline_unix", "Drain deadline unix timestamp", ServerLifecycle.DeadlineUnix);
            AppendGauge(sb, prefix + "http_active_requests", "In-flight HTTP requests", OpsMetrics.HttpActiveRequests);
            AppendGauge(sb, prefix + "http_requests_total", "Total HTTP requests handled", OpsMetrics.HttpRequestsTotal);

            var process = ProcessMetrics.Snapshot();
            AppendGauge(sb, prefix + "process_working_set_bytes", "Process working set in bytes", process.WorkingSetMb * 1024 * 1024);
            AppendGauge(sb, prefix + "process_cpu_percent", "Process CPU usage percent", process.CpuPercent);
            AppendGauge(sb, prefix + "process_threads", "Process thread count", process.ThreadCount);
            AppendGauge(sb, prefix + "process_gc_heap_bytes", "Managed GC heap in bytes", process.GcHeapMb * 1024 * 1024);

            List<GaugeEntry> custom;
            lock (Sync)
            {
                custom = new List<GaugeEntry>(Gauges.Values);
            }

            custom.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            foreach (var gauge in custom)
            {
                double value;
                try
                {
                    value = gauge.Value() ?? double.NaN;
                }
                catch
                {
                    value = double.NaN;
                }

                AppendGauge(sb, prefix + gauge.Name, gauge.Help, value);
            }

            return sb.ToString();
        }

        static void AppendGauge(StringBuilder sb, string name, string help, double value, string? labels = null)
        {
            if (!string.IsNullOrEmpty(help)) sb.Append("# HELP ").Append(name).Append(' ').Append(help).Append('\n');
            sb.Append("# TYPE ").Append(name).Append(" gauge\n");
            sb.Append(name);
            if (!string.IsNullOrEmpty(labels)) sb.Append('{').Append(labels).Append('}');
            sb.Append(' ').Append(FormatDouble(value)).Append('\n');
        }

        static string FormatDouble(double value)
        {
            if (double.IsNaN(value)) return "NaN";
            if (double.IsPositiveInfinity(value)) return "+Inf";
            if (double.IsNegativeInfinity(value)) return "-Inf";
            return value.ToString("0.##########", CultureInfo.InvariantCulture);
        }

        static string EscapeLabel(string? value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return value!.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n");
        }
    }
}
