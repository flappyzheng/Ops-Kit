using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace OpsKit.AspNetCore
{
    /// <summary>
    /// OpsKit 统一中间件（不依赖 Endpoint Routing / MVC，可直接 Use 到任何 ASP.NET Core 管线，包括第三方框架的 Web 管线）：
    /// <list type="bullet">
    /// <item>/admin...：Basic Auth → 管理端页面 / 生命周期排空 / 审计 / 自定义接口；</item>
    /// <item>/healthCheck /ready /version /metrics：K8s 探针与监控；</item>
    /// <item>/internal/drain /internal/shutdown：仅本机回环可调用的 preStop 排空；</item>
    /// <item>其余请求：记录 HTTP 在途/总请求数后交给 next。</item>
    /// </list>
    /// </summary>
    public sealed class OpsKitMiddleware
    {
        public const string AdminUserItemKey = "OpsAdminUser";

        readonly RequestDelegate _next;
        readonly OpsKitOptions _options;
        readonly AdminAuth _auth;
        readonly OpsKitAdminRegistry _registry;

        public OpsKitMiddleware(RequestDelegate next, OpsKitOptions options, AdminAuth auth, OpsKitAdminRegistry registry)
        {
            _next = next;
            _options = options;
            _auth = auth;
            _registry = registry;
        }

        public async Task InvokeAsync(HttpContext context)
        {
            OpsMetrics.BeginHttpRequest();
            try
            {
                await HandleAsync(context).ConfigureAwait(false);
            }
            finally
            {
                OpsMetrics.EndHttpRequest();
            }
        }

        async Task HandleAsync(HttpContext context)
        {
            var path = NormalizePath(context.Request.Path.Value);
            var adminPath = NormalizePath(_options.AdminPath);
            var method = context.Request.Method ?? "GET";

            if (IsUnder(path, adminPath))
            {
                await HandleAdminAsync(context, method, path, adminPath).ConfigureAwait(false);
                return;
            }

            if (await TryHandleOpsAsync(context, method, path).ConfigureAwait(false)) return;

            await _next(context).ConfigureAwait(false);
        }

        static string NormalizePath(string? path)
        {
            if (string.IsNullOrEmpty(path)) return "/";
            if (path!.Length > 1 && path.EndsWith("/", StringComparison.Ordinal)) return path.TrimEnd('/');
            return path;
        }

        static bool IsUnder(string path, string basePath)
        {
            if (path == basePath) return true;
            return path.StartsWith(basePath + "/", StringComparison.OrdinalIgnoreCase);
        }

        // ---------------- 运维接口 ----------------

        async Task<bool> TryHandleOpsAsync(HttpContext context, string method, string path)
        {
            if (path == NormalizePath(_options.HealthPath))
            {
                if (!RequireMethod(context, method, "GET")) return true;
                var live = ServerLifecycle.IsLive;
                context.Response.StatusCode = live ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable;
                context.Response.ContentType = "application/json; charset=utf-8";
                await context.Response.WriteAsync(OpsJson.Serialize(new { status = live ? "ok" : "unhealthy" })).ConfigureAwait(false);
                return true;
            }

            if (path == NormalizePath(_options.ReadyPath))
            {
                if (!RequireMethod(context, method, "GET")) return true;
                var ready = ServerLifecycle.IsReady;
                context.Response.StatusCode = ready ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable;
                context.Response.ContentType = "application/json; charset=utf-8";
                await context.Response.WriteAsync(OpsJson.Serialize(new
                {
                    ready,
                    state = ServerLifecycle.Phase.ToString(),
                    reason = ready ? string.Empty : ServerLifecycle.ReadinessFailureReason,
                })).ConfigureAwait(false);
                return true;
            }

            if (path == NormalizePath(_options.VersionPath))
            {
                if (!RequireMethod(context, method, "GET")) return true;
                await WriteJsonAsync(context, StatusCodes.Status200OK, LifecycleJson(LifecycleNode(), null, null, false)).ConfigureAwait(false);
                return true;
            }

            if (path == NormalizePath(_options.MetricsPath))
            {
                if (!RequireMethod(context, method, "GET")) return true;
                context.Response.StatusCode = StatusCodes.Status200OK;
                context.Response.ContentType = "text/plain; version=0.0.4; charset=utf-8";
                await context.Response.WriteAsync(OpsMetrics.RenderPrometheus()).ConfigureAwait(false);
                return true;
            }

            if (path == NormalizePath(_options.InternalDrainPath))
            {
                if (!RequireMethod(context, method, "POST")) return true;
                if (!await RequireLoopbackAsync(context).ConfigureAwait(false)) return true;
                var (timeoutSec, reason) = await ReadLifecycleArgsAsync(context).ConfigureAwait(false);
                var effectiveReason = string.IsNullOrWhiteSpace(reason) ? "http-drain" : reason!;
                var started = ServerLifecycle.BeginDrain(effectiveReason, timeoutSec.HasValue ? TimeSpan.FromSeconds(ClampSeconds(timeoutSec.Value)) : (TimeSpan?)null);
                await WriteJsonAsync(context, StatusCodes.Status200OK, LifecycleJson(LifecycleNode(), true, started, true)).ConfigureAwait(false);
                return true;
            }

            if (path == NormalizePath(_options.InternalShutdownPath))
            {
                if (!RequireMethod(context, method, "POST")) return true;
                if (!await RequireLoopbackAsync(context).ConfigureAwait(false)) return true;
                var (timeoutSec, reason) = await ReadLifecycleArgsAsync(context).ConfigureAwait(false);
                var effectiveReason = string.IsNullOrWhiteSpace(reason) ? "http-shutdown" : reason!;
                var seconds = ClampSeconds(timeoutSec ?? 0);
                var started = ServerLifecycle.BeginDrain(effectiveReason, TimeSpan.FromSeconds(seconds));
                await WriteJsonAsync(context, StatusCodes.Status200OK, LifecycleJson(LifecycleNode(), true, started, true)).ConfigureAwait(false);
                return true;
            }

            return false;
        }

        static bool RequireMethod(HttpContext context, string actual, string expected)
        {
            if (string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase)) return true;
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            context.Response.Headers["Allow"] = expected;
            return false;
        }

        async Task<bool> RequireLoopbackAsync(HttpContext context)
        {
            var remote = context.Connection.RemoteIpAddress;
            if (remote != null && IPAddress.IsLoopback(remote)) return true;
            await WriteJsonAsync(context, StatusCodes.Status403Forbidden, OpsJson.Serialize(new { ok = false, message = "仅本机回环可调用" })).ConfigureAwait(false);
            return false;
        }

        // ---------------- 管理端 ----------------

        async Task HandleAdminAsync(HttpContext context, string method, string path, string adminPath)
        {
            if (_auth.Disabled)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            var authResult = _auth.Authenticate(context.Request.Headers.Authorization.ToString(), out var user);
            if (authResult != AdminAuthResult.Ok)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.Headers["WWW-Authenticate"] = $"Basic realm=\"{_auth.Realm}\", charset=\"UTF-8\"";
                context.Response.ContentType = "text/plain; charset=utf-8";
                await context.Response.WriteAsync(authResult == AdminAuthResult.Missing ? "需要管理员账号" : "管理员账号或密码错误").ConfigureAwait(false);
                return;
            }

            context.Items[AdminUserItemKey] = user;

            var relative = path.Length <= adminPath.Length ? string.Empty : path.Substring(adminPath.Length);
            if (relative.Length == 0 || relative == "/")
            {
                if (!RequireMethod(context, method, "GET")) return;
                context.Response.StatusCode = StatusCodes.Status200OK;
                context.Response.ContentType = "text/html; charset=utf-8";
                await context.Response.WriteAsync(OpsKitAdminPage.Render(_options, _registry, adminPath)).ConfigureAwait(false);
                return;
            }

            if (relative == "/api/overview")
            {
                if (!RequireMethod(context, method, "GET")) return;
                await WriteJsonAsync(context, StatusCodes.Status200OK, OpsJson.Serialize(BuildOverview())).ConfigureAwait(false);
                return;
            }

            if (relative == "/api/lifecycle/status")
            {
                if (!RequireMethod(context, method, "GET")) return;
                await WriteJsonAsync(context, StatusCodes.Status200OK, OpsJson.Serialize(LifecycleNode())).ConfigureAwait(false);
                return;
            }

            if (relative == "/api/lifecycle/drain" || relative == "/api/lifecycle/shutdown")
            {
                if (!RequireMethod(context, method, "POST")) return;
                var isShutdown = relative.EndsWith("shutdown", StringComparison.Ordinal);
                var (timeoutSec, reason) = await ReadLifecycleArgsAsync(context).ConfigureAwait(false);
                var fallbackReason = isShutdown ? "admin-shutdown" : "admin-drain";
                var effectiveReason = string.IsNullOrWhiteSpace(reason) ? fallbackReason : reason!;
                TimeSpan? timeout;
                int auditSeconds;
                if (timeoutSec.HasValue)
                {
                    auditSeconds = ClampSeconds(timeoutSec.Value);
                    timeout = TimeSpan.FromSeconds(auditSeconds);
                }
                else if (isShutdown)
                {
                    auditSeconds = 0;
                    timeout = TimeSpan.Zero;
                }
                else
                {
                    auditSeconds = (int)ServerLifecycle.DefaultTimeout.TotalSeconds;
                    timeout = null;
                }

                var started = ServerLifecycle.BeginDrain(effectiveReason, timeout);
                Audit(context, user, isShutdown ? "lifecycleShutdown" : "lifecycleDrain", effectiveReason,
                    $"timeoutSec={(timeoutSec.HasValue ? timeoutSec.Value.ToString() : (isShutdown ? "0" : "default"))}", true, started ? "started" : "already-draining");
                await WriteJsonAsync(context, StatusCodes.Status200OK, LifecycleJson(LifecycleNode(), true, started, true)).ConfigureAwait(false);
                return;
            }

            if (relative == "/api/audit")
            {
                if (!RequireMethod(context, method, "GET")) return;
                var limit = 100;
                if (int.TryParse(context.Request.Query["limit"], out var parsed)) limit = parsed;
                await WriteJsonAsync(context, StatusCodes.Status200OK, OpsJson.Serialize(new { entries = AdminAuditLog.Snapshot(limit) })).ConfigureAwait(false);
                return;
            }

            if (relative == "/api/routes")
            {
                if (!RequireMethod(context, method, "GET")) return;
                await WriteJsonAsync(context, StatusCodes.Status200OK, OpsJson.Serialize(new { routes = _registry.Routes })).ConfigureAwait(false);
                return;
            }

            if (relative.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
            {
                var sub = relative.Substring("/api/".Length).Trim('/');
                if (!_registry.TryMatch(method, sub, out var route))
                {
                    await WriteJsonAsync(context, StatusCodes.Status404NotFound, OpsJson.Serialize(new { ok = false, message = "未找到接口 " + method + " " + sub })).ConfigureAwait(false);
                    return;
                }

                await HandleCustomRouteAsync(context, user, route, sub).ConfigureAwait(false);
                return;
            }

            context.Response.StatusCode = StatusCodes.Status404NotFound;
        }

        async Task HandleCustomRouteAsync(HttpContext context, string user, OpsKitAdminRegistry.Route route, string sub)
        {
            JsonNode? body = null;
            string? rawBody = null;
            if (string.Equals(route.Method, "POST", StringComparison.OrdinalIgnoreCase))
            {
                rawBody = await ReadBodyAsync(context).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(rawBody))
                {
                    try
                    {
                        body = JsonNode.Parse(rawBody!);
                    }
                    catch (Exception)
                    {
                        await WriteJsonAsync(context, StatusCodes.Status400BadRequest, OpsJson.Serialize(new { ok = false, message = "请求体不是合法 JSON" })).ConfigureAwait(false);
                        return;
                    }
                }
            }

            try
            {
                var json = await route.Handler(context, body).ConfigureAwait(false);
                // 业务 handler 可显式设置 Response.StatusCode（如 400/404）来返回非 200 状态码
                var statusCode = context.Response.StatusCode == 0 ? StatusCodes.Status200OK : context.Response.StatusCode;
                if (string.Equals(route.Method, "POST", StringComparison.OrdinalIgnoreCase))
                {
                    Audit(context, user, sub, context.Request.Query["target"].ToString(), rawBody ?? string.Empty, statusCode < 400, string.Empty);
                }

                await WriteJsonAsync(context, statusCode, json ?? "null").ConfigureAwait(false);
            }
            catch (Exception e)
            {
                OpsLog.WriteError($"[Admin] 调用 {route.Method} {sub} 异常：{e}");
                if (string.Equals(route.Method, "POST", StringComparison.OrdinalIgnoreCase))
                {
                    Audit(context, user, sub, context.Request.Query["target"].ToString(), rawBody ?? string.Empty, false, e.Message);
                }

                await WriteJsonAsync(context, StatusCodes.Status500InternalServerError, OpsJson.Serialize(new { ok = false, message = e.Message })).ConfigureAwait(false);
            }
        }

        // ---------------- 公共辅助 ----------------

        Dictionary<string, object?> LifecycleNode()
        {
            var deadlineUnix = ServerLifecycle.DeadlineUnix;
            return new Dictionary<string, object?>
            {
                ["version"] = ServerLifecycle.Version,
                ["instance"] = ServerLifecycle.InstanceId,
                ["state"] = ServerLifecycle.Phase.ToString(),
                ["phase"] = (int)ServerLifecycle.Phase,
                ["startedAtUtc"] = ServerLifecycle.StartedAtUtc.ToString("O"),
                ["uptimeSeconds"] = ServerLifecycle.UptimeSeconds,
                ["deadlineUnix"] = deadlineUnix,
                ["deadlineUtc"] = deadlineUnix > 0 ? DateTimeOffset.FromUnixTimeSeconds(deadlineUnix).UtcDateTime.ToString("O") : null,
                ["reason"] = ServerLifecycle.Reason,
                ["timeoutSeconds"] = Math.Round(ServerLifecycle.Timeout.TotalSeconds, 1),
                ["activeHttpRequests"] = OpsMetrics.HttpActiveRequests,
                ["httpRequestsTotal"] = OpsMetrics.HttpRequestsTotal,
                ["drainCount"] = ServerLifecycle.DrainCount,
                ["lastDrainDurationMs"] = ServerLifecycle.LastDrainDurationMs,
                ["ready"] = ServerLifecycle.IsReady,
                ["readyReason"] = ServerLifecycle.ReadinessFailureReason,
            };
        }

        static string LifecycleJson(Dictionary<string, object?> node, bool? ok, bool? started, bool includeLifecycleShape)
        {
            if (ok.HasValue) node["ok"] = ok.Value;
            if (started.HasValue) node["started"] = started.Value;
            return OpsJson.Serialize(node);
        }

        object BuildOverview()
        {
            return new Dictionary<string, object?>
            {
                ["lifecycle"] = LifecycleNode(),
                ["process"] = OpsJson.Parse(OpsJson.Serialize(ProcessMetrics.Snapshot())),
                ["server"] = new Dictionary<string, object?>
                {
                    ["mode"] = _options.ResolveMode(),
                    ["version"] = ServerLifecycle.Version,
                    ["instance"] = ServerLifecycle.InstanceId,
                    ["envPrefix"] = _options.EnvPrefix,
                    ["startedAtUtc"] = ServerLifecycle.StartedAtUtc.ToString("O"),
                    ["now"] = DateTime.UtcNow.ToString("O"),
                    ["adminUsers"] = _auth.Users,
                    ["usesDefaultAccount"] = _auth.UsesDefaultAccount,
                },
                ["http"] = new Dictionary<string, object?>
                {
                    ["active"] = OpsMetrics.HttpActiveRequests,
                    ["total"] = OpsMetrics.HttpRequestsTotal,
                },
                ["routes"] = _registry.Routes,
            };
        }

        async Task<(int? TimeoutSec, string? Reason)> ReadLifecycleArgsAsync(HttpContext context)
        {
            int? timeout = null;
            string? reason = null;

            if (int.TryParse(context.Request.Query["timeoutSec"], out var queryTimeout)) timeout = queryTimeout;
            if (!string.IsNullOrWhiteSpace(context.Request.Query["reason"])) reason = context.Request.Query["reason"].ToString();

            if (HttpMethods.IsPost(context.Request.Method) && string.IsNullOrEmpty(context.Request.Query["timeoutSec"]))
            {
                var raw = await ReadBodyAsync(context).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    var node = OpsJson.Parse(raw);
                    if (node is JsonObject obj)
                    {
                        if (obj["timeoutSec"] is JsonValue timeoutValue)
                        {
                            if (timeoutValue.TryGetValue<int>(out var parsed)) timeout = parsed;
                            else if (timeoutValue.TryGetValue<string>(out var text) && int.TryParse(text, out var parsedText)) timeout = parsedText;
                        }

                        if (string.IsNullOrEmpty(reason) && obj["reason"] is JsonValue reasonValue && reasonValue.TryGetValue<string>(out var reasonText))
                        {
                            reason = reasonText;
                        }
                    }
                }
            }

            return (timeout, reason);
        }

        static async Task<string> ReadBodyAsync(HttpContext context)
        {
            using var reader = new StreamReader(context.Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            return await reader.ReadToEndAsync().ConfigureAwait(false);
        }

        static int ClampSeconds(int seconds)
        {
            if (seconds < 0) return 0;
            if (seconds > 3600) return 3600;
            return seconds;
        }

        static string ResolveClientIp(HttpContext context)
        {
            var forwarded = context.Request.Headers["X-Forwarded-For"].ToString();
            if (!string.IsNullOrWhiteSpace(forwarded))
            {
                var comma = forwarded.IndexOf(',');
                return (comma > 0 ? forwarded.Substring(0, comma) : forwarded).Trim();
            }

            return context.Connection.RemoteIpAddress?.ToString() ?? string.Empty;
        }

        void Audit(HttpContext context, string? user, string action, string? target, string? args, bool ok, string? message)
        {
            AdminAuditLog.Add(user, ResolveClientIp(context), action, target, args, ok, message);
        }

        static async Task WriteJsonAsync(HttpContext context, int statusCode, string json)
        {
            context.Response.StatusCode = statusCode;
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.WriteAsync(json).ConfigureAwait(false);
        }
    }
}
