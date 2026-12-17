using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;

namespace OpsKit.AspNetCore
{
    public static class OpsKitHostExtensions
    {
        static readonly object SignalSync = new object();
        static bool _activeRequestStopRegistered;

        /// <summary>
        /// 一行接入 OpsKit：注册 /admin 管理端、/healthCheck /ready /version /metrics、/internal/drain /internal/shutdown，
        /// 并对所有请求统计在途/总请求数。必须在 UseRouting/UseEndpoints 之前或任意早期位置调用。
        /// </summary>
        /// <param name="app">ASP.NET Core 管线（WebApplication 或任意 IApplicationBuilder 管线均可）。</param>
        /// <param name="options">配置；为空时使用 <see cref="ServerLifecycle.Options"/>（若未 Configure 则用默认 OPS_ 前缀）。</param>
        /// <param name="configureRegistry">注册业务自定义管理接口（/admin/api/xxx）。</param>
        public static OpsKitAdminRegistry UseOpsKit(this IApplicationBuilder app, OpsKitOptions? options = null, Action<OpsKitAdminRegistry>? configureRegistry = null)
        {
            if (app == null) throw new ArgumentNullException(nameof(app));
            if (options != null) ServerLifecycle.Configure(options);

            var effective = ServerLifecycle.Options;
            AdminAuditLog.Configure(effective.AuditCapacity);
            var auth = AdminAuth.FromEnvironment(effective);

            if (auth.Disabled)
            {
                OpsLog.WriteWarning($"[OpsKit] 管理端已禁用（{effective.EnvPrefix}ADMIN_DISABLE=1，或 prod 环境未配置 {effective.EnvPrefix}ADMIN_ACCOUNTS / {effective.EnvPrefix}ADMIN_USER+{effective.EnvPrefix}ADMIN_PASSWORD）");
            }
            else if (auth.UsesDefaultAccount)
            {
                OpsLog.WriteWarning($"[OpsKit] 管理端使用内置默认账号 admin/admin123（仅非生产环境）；上线请配置 {effective.EnvPrefix}ADMIN_ACCOUNTS");
            }
            else
            {
                OpsLog.WriteInfo($"[OpsKit] 管理端已启用 {effective.AdminPath}，账号：{auth.Describe()}");
            }

            var registry = new OpsKitAdminRegistry();
            configureRegistry?.Invoke(registry);

            if (!_activeRequestStopRegistered)
            {
                lock (SignalSync)
                {
                    if (!_activeRequestStopRegistered)
                    {
                        ServerLifecycle.RegisterGracefulStopHandler(() => WaitForActiveRequestsAsync(TimeSpan.FromSeconds(5)));
                        _activeRequestStopRegistered = true;
                    }
                }
            }

            app.UseMiddleware<OpsKitMiddleware>(effective, auth, registry);
            return registry;
        }

        /// <summary>等待在途 HTTP 请求归零（最多等 timeout），可作为 graceful stop handler 调用。</summary>
        public static async Task WaitForActiveRequestsAsync(TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (OpsMetrics.HttpActiveRequests > 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// 注册 SIGTERM / SIGINT 处理：进入 Draining 排空后再退出（需 .NET 6+，Windows/Linux 均支持）。
        /// 返回的对象 Dispose 时注销信号。
        /// </summary>
        public static IDisposable RegisterOpsKitSignals(string sigtermReason = "sigterm", string sigintReason = "sigint")
        {
            var signals = new CompositeSignalRegistration();
            signals.Add(PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
            {
                context.Cancel = true;
                ServerLifecycle.BeginDrain(sigtermReason);
            }));
            signals.Add(PosixSignalRegistration.Create(PosixSignal.SIGINT, context =>
            {
                context.Cancel = true;
                ServerLifecycle.BeginDrain(sigintReason);
            }));
            return signals;
        }

        sealed class CompositeSignalRegistration : IDisposable
        {
            readonly System.Collections.Generic.List<IDisposable> _items = new System.Collections.Generic.List<IDisposable>();

            public void Add(IDisposable item) => _items.Add(item);

            public void Dispose()
            {
                foreach (var item in _items)
                {
                    try { item.Dispose(); } catch { }
                }

                _items.Clear();
            }
        }
    }
}
