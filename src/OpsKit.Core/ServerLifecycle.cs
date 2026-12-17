using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OpsKit
{
    public enum ServerLifecyclePhase
    {
        Running = 0,
        Draining = 1,
        Stopping = 2,
        Stopped = 3,
    }

    /// <summary>
    /// 进程级优雅发布状态机：Running → Draining → Stopping → Stopped。
    /// <list type="number">
    /// <item>入口（SIGTERM / SIGINT / 管理端 drain / 本机 /internal/drain）只调用 <see cref="BeginDrain"/>；</item>
    /// <item>排空阶段执行已注册的 drain handler（通知在线玩家、刷盘、等待/强制结束房间）；</item>
    /// <item>执行 graceful stop handlers（停 HTTP 监听、等在途请求）；</item>
    /// <item>调用 shutdown callback（取消 Host 的 CancellationToken，让进程退出）。</item>
    /// </list>
    /// 与具体框架无关：任何 .NET 服务在启动时 Configure 并注册回调即可。
    /// </summary>
    public static class ServerLifecycle
    {
        static readonly object Gate = new object();
        static readonly List<Func<Task>> GracefulStopHandlers = new List<Func<Task>>();
        static readonly List<Func<Task>> StoppingHandlers = new List<Func<Task>>();

        static OpsKitOptions _options = new OpsKitOptions();
        static string _instanceId = string.Empty;
        static string _version = string.Empty;
        static DateTime _startedAtUtc = DateTime.UtcNow;

        static int _phase = (int)ServerLifecyclePhase.Running;
        static long _deadlineUnix;
        static DateTime _deadlineUtc;
        static TimeSpan _timeout = TimeSpan.FromSeconds(120);
        static string _reason = string.Empty;
        static Func<TimeSpan, string, Task>? _drainHandler;
        static Action? _shutdownRequested;
        static Func<bool>? _livenessProbe;
        static Func<bool>? _readinessProbe;
        static Task? _drainTask;
        static int _drainCount;
        static long _lastDrainDurationMs = -1;

        public static OpsKitOptions Options => _options;

        public static string InstanceId => _instanceId;

        public static string Version => _version;

        public static DateTime StartedAtUtc => _startedAtUtc;

        public static long UptimeSeconds => Math.Max(0L, (long)(DateTime.UtcNow - _startedAtUtc).TotalSeconds);

        public static int DrainCount => Volatile.Read(ref _drainCount);

        public static long LastDrainDurationMs => Interlocked.Read(ref _lastDrainDurationMs);

        public static ServerLifecyclePhase Phase => (ServerLifecyclePhase)Volatile.Read(ref _phase);

        public static bool IsRunning => Phase == ServerLifecyclePhase.Running;

        public static bool IsDraining => Phase == ServerLifecyclePhase.Draining;

        public static bool IsShuttingDown => Phase != ServerLifecyclePhase.Running;

        public static long DeadlineUnix => Interlocked.Read(ref _deadlineUnix);

        public static DateTime DeadlineUtc
        {
            get
            {
                lock (Gate) return _deadlineUtc;
            }
        }

        public static TimeSpan Timeout
        {
            get
            {
                lock (Gate) return _timeout;
            }
        }

        public static string Reason
        {
            get
            {
                lock (Gate) return _reason;
            }
        }

        public static TimeSpan DefaultTimeout
        {
            get
            {
                var fromEnv = ParseTimeoutSeconds(_options.ReadEnv("DRAIN_TIMEOUT_SECONDS"), int.MinValue);
                if (fromEnv >= 0) return TimeSpan.FromSeconds(fromEnv);
                var configured = _options.DefaultDrainTimeoutSeconds;
                if (configured < 0) configured = 0;
                if (configured > 3600) configured = 3600;
                return TimeSpan.FromSeconds(configured);
            }
        }

        /// <summary>是否就绪：Running 且（可选）readinessProbe 通过。</summary>
        public static bool IsReady
        {
            get
            {
                if (Phase != ServerLifecyclePhase.Running) return false;
                var probe = _readinessProbe;
                if (probe == null) return true;
                try
                {
                    return probe();
                }
                catch
                {
                    return false;
                }
            }
        }

        public static bool IsLive
        {
            get
            {
                var probe = _livenessProbe;
                if (probe == null) return true;
                try
                {
                    return probe();
                }
                catch
                {
                    return false;
                }
            }
        }

        public static string ReadinessFailureReason
        {
            get
            {
                if (Phase != ServerLifecyclePhase.Running) return "lifecycle=" + Phase;
                var probe = _readinessProbe;
                if (probe == null) return string.Empty;
                try
                {
                    return probe() ? string.Empty : "readiness probe failed";
                }
                catch (Exception e)
                {
                    return "readiness probe threw: " + e.Message;
                }
            }
        }

        /// <summary>在进程启动最早阶段调用一次：解析实例 id / 版本 / 默认超时。</summary>
        public static void Configure(OpsKitOptions options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));

            lock (Gate)
            {
                _options = options;
                _instanceId = ResolveInstanceId(
                    options.InstanceId,
                    options.ReadEnv("INSTANCE_ID"),
                    Environment.GetEnvironmentVariable("POD_NAME"),
                    Environment.GetEnvironmentVariable("HOSTNAME"),
                    Environment.MachineName,
                    System.Diagnostics.Process.GetCurrentProcess().Id);
                _version = options.ResolveVersion();
                _startedAtUtc = DateTime.UtcNow;
                _timeout = DefaultTimeout;
            }
        }

        public static string ResolveInstanceId(string? configured, string? prefixedInstanceId, string? podName, string? hostname, string? machineName, int processId)
        {
            if (!string.IsNullOrWhiteSpace(configured)) return configured!.Trim();
            if (!string.IsNullOrWhiteSpace(prefixedInstanceId)) return prefixedInstanceId!.Trim();
            if (!string.IsNullOrWhiteSpace(podName)) return podName!.Trim();
            if (!string.IsNullOrWhiteSpace(hostname)) return hostname!.Trim();
            return (machineName ?? "host") + ":" + processId;
        }

        public static int ParseTimeoutSeconds(string? text, int fallback = 120)
        {
            if (!int.TryParse(text, out var seconds)) return fallback;
            if (seconds < 0) return 0;
            if (seconds > 3600) return 3600;
            return seconds;
        }

        /// <summary>排空完成后调用：取消 Host 的 CancellationTokenSource，让进程退出。</summary>
        public static void ConfigureShutdownCallback(Action? callback)
        {
            lock (Gate) _shutdownRequested = callback;
        }

        /// <summary>注册排空执行器（通知在线玩家 / 刷盘 / 等待房间结束），参数：超时、原因。</summary>
        public static void RegisterDrainHandler(Func<TimeSpan, string, Task>? handler)
        {
            lock (Gate) _drainHandler = handler;
        }

        /// <summary>注册收尾动作（停 HTTP 监听、等待在途请求等），排空完成后按注册顺序执行。</summary>
        public static void RegisterGracefulStopHandler(Func<Task> handler)
        {
            if (handler == null) return;
            lock (Gate) GracefulStopHandlers.Add(handler);
        }

        /// <summary>注册进入 Stopping 阶段时执行的动作（在 graceful stop 之后、shutdown 回调之前）。</summary>
        public static void RegisterStoppingHandler(Func<Task> handler)
        {
            if (handler == null) return;
            lock (Gate) StoppingHandlers.Add(handler);
        }

        public static void ClearGracefulStopHandlers()
        {
            lock (Gate)
            {
                GracefulStopHandlers.Clear();
                StoppingHandlers.Clear();
            }
        }

        /// <summary>可选 liveness 探针（/healthCheck 用，默认只看进程存活）。</summary>
        public static void SetLivenessProbe(Func<bool>? probe)
        {
            _livenessProbe = probe;
        }

        /// <summary>可选 readiness 探针（/ready 用；Running 期间返回 false 时 /ready 返回 503）。</summary>
        public static void SetReadinessProbe(Func<bool>? probe)
        {
            _readinessProbe = probe;
        }

        /// <summary>进入 Draining 并启动排空流程；重复调用返回 false。</summary>
        public static bool BeginDrain(string reason = "manual", TimeSpan? timeout = null)
        {
            if (Interlocked.CompareExchange(ref _phase, (int)ServerLifecyclePhase.Draining,
                    (int)ServerLifecyclePhase.Running) != (int)ServerLifecyclePhase.Running)
            {
                return false;
            }

            var effectiveTimeout = timeout ?? DefaultTimeout;
            if (effectiveTimeout < TimeSpan.Zero) effectiveTimeout = TimeSpan.Zero;
            if (effectiveTimeout > TimeSpan.FromHours(1)) effectiveTimeout = TimeSpan.FromHours(1);

            Interlocked.Increment(ref _drainCount);
            Interlocked.Exchange(ref _lastDrainDurationMs, -1);

            var deadline = DateTime.UtcNow.Add(effectiveTimeout);
            lock (Gate)
            {
                _reason = reason ?? string.Empty;
                _timeout = effectiveTimeout;
                _deadlineUtc = deadline;
                Interlocked.Exchange(ref _deadlineUnix, new DateTimeOffset(deadline).ToUnixTimeSeconds());
            }

            OpsLog.WriteInfo($"[Lifecycle] 进入 Draining reason={_reason} timeout={effectiveTimeout.TotalSeconds:0.#}s deadline={deadline:O}");
            var task = RunDrainAsync(effectiveTimeout, _reason);
            lock (Gate) _drainTask = task;
            return true;
        }

        static async Task RunDrainAsync(TimeSpan timeout, string reason)
        {
            var startedAt = DateTime.UtcNow;
            Func<TimeSpan, string, Task>? handler;
            lock (Gate) handler = _drainHandler;

            try
            {
                if (handler != null)
                {
                    var handlerTask = handler(timeout, reason);
                    var guard = timeout + TimeSpan.FromSeconds(10);
                    var finished = await Task.WhenAny(handlerTask, Task.Delay(guard)).ConfigureAwait(false);

                    if (finished != handlerTask)
                    {
                        OpsLog.WriteWarning($"[Lifecycle] 排空处理超过保护时间 {guard.TotalSeconds:0.#}s，继续退出");
                    }
                    else
                    {
                        await handlerTask.ConfigureAwait(false);
                    }
                }
            }
            catch (Exception e)
            {
                OpsLog.WriteError($"[Lifecycle] 排空过程异常：{e}");
            }

            var stopHandlers = SnapshotHandlers(GracefulStopHandlers);
            await RunHandlersAsync(stopHandlers, "收尾动作").ConfigureAwait(false);

            var stoppingHandlers = SnapshotHandlers(StoppingHandlers);
            await RunHandlersAsync(stoppingHandlers, "停止动作").ConfigureAwait(false);

            Action? shutdown;
            lock (Gate) shutdown = _shutdownRequested;

            Volatile.Write(ref _phase, (int)ServerLifecyclePhase.Stopping);
            Interlocked.Exchange(ref _lastDrainDurationMs,
                Math.Max(0L, (long)(DateTime.UtcNow - startedAt).TotalMilliseconds));
            OpsLog.WriteInfo($"[Lifecycle] 排空完成，请求 Host 优雅退出，耗时 {LastDrainDurationMs}ms");

            try
            {
                shutdown?.Invoke();
            }
            catch (Exception e)
            {
                OpsLog.WriteError($"[Lifecycle] 触发 Host 关闭失败：{e}");
            }
        }

        static List<Func<Task>> SnapshotHandlers(List<Func<Task>> source)
        {
            lock (Gate) return new List<Func<Task>>(source);
        }

        static async Task RunHandlersAsync(List<Func<Task>> handlers, string label)
        {
            foreach (var stop in handlers)
            {
                try
                {
                    await stop().ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    OpsLog.WriteWarning($"[Lifecycle] {label}异常：{e.Message}");
                }
            }
        }

        public static void MarkStopped()
        {
            Volatile.Write(ref _phase, (int)ServerLifecyclePhase.Stopped);
        }

        public static async Task WaitForDrainAsync()
        {
            Task? task;
            lock (Gate) task = _drainTask;
            if (task != null) await task.ConfigureAwait(false);
        }

        /// <summary>单测重置状态（不影响生产）。</summary>
        public static void ResetForTests()
        {
            Volatile.Write(ref _phase, (int)ServerLifecyclePhase.Running);
            lock (Gate)
            {
                _options = new OpsKitOptions();
                _instanceId = string.Empty;
                _version = string.Empty;
                _startedAtUtc = DateTime.UtcNow;
                _deadlineUnix = 0;
                _deadlineUtc = default;
                _timeout = TimeSpan.FromSeconds(_options.DefaultDrainTimeoutSeconds);
                _reason = string.Empty;
                _drainHandler = null;
                _shutdownRequested = null;
                _livenessProbe = null;
                _readinessProbe = null;
                _drainTask = null;
                _drainCount = 0;
                _lastDrainDurationMs = -1;
                GracefulStopHandlers.Clear();
                StoppingHandlers.Clear();
            }
        }

        public static Task? CurrentDrainTask
        {
            get
            {
                lock (Gate) return _drainTask;
            }
        }
    }
}
