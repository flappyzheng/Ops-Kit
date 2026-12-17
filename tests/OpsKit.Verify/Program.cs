using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpsKit;
using OpsKit.AspNetCore;

namespace OpsKit.Verify
{
    internal static class Program
    {
        static int _passed;
        static int _failed;

        static async Task<int> Main()
        {
            Console.OutputEncoding = Encoding.UTF8;

            Run("parse timeout / instance id helpers", TestParsing);
            Run("options env resolution", TestOptionsEnv);
            Run("lifecycle drain flow + handler order", TestLifecycleDrainFlow);
            await RunAsync("lifecycle probes", TestLifecycleProbes);
            await RunAsync("lifecycle drain handler exception still finishes", TestLifecycleDrainException);
            Run("admin auth parse + default account", TestAdminAuthDefault);
            Run("admin auth prod / disable / explicit accounts", TestAdminAuthProdAndExplicit);
            Run("audit log ring buffer", TestAuditLog);
            Run("prometheus metrics rendering", TestMetrics);
            await RunAsync("http endpoints (admin / ops / custom routes)", TestHttpEndpoints);
            await RunAsync("http lifecycle drain + internal shutdown", TestHttpLifecycle);
            await RunAsync("http internal shutdown json body", TestHttpLifecycleShutdownBody);
            await RunAsync("disabled admin returns 404", TestDisabledAdmin);
            await RunAsync("readiness probe over http", TestHttpReadiness);

            Console.WriteLine();
            Console.WriteLine($"RESULT passed={_passed} failed={_failed}");
            return _failed == 0 ? 0 : 1;
        }

        // ---------------- harness ----------------

        static void Run(string name, Action test)
        {
            ResetAll();
            try
            {
                test();
                _passed++;
                Console.WriteLine("[PASS] " + name);
            }
            catch (Exception e)
            {
                _failed++;
                Console.WriteLine("[FAIL] " + name + " -> " + e.Message);
            }
            finally
            {
                ResetAll();
            }
        }

        static async Task RunAsync(string name, Func<Task> test)
        {
            ResetAll();
            try
            {
                await test();
                _passed++;
                Console.WriteLine("[PASS] " + name);
            }
            catch (Exception e)
            {
                _failed++;
                Console.WriteLine("[FAIL] " + name + " -> " + e.Message);
            }
            finally
            {
                ResetAll();
            }
        }

        static void ResetAll()
        {
            OpsLog.Info = _ => { };
            OpsLog.Warning = _ => { };
            OpsLog.Error = _ => { };
            ServerLifecycle.ResetForTests();
            OpsMetrics.ResetForTests();
            AdminAuditLog.ClearForTests();
            AdminAuditLog.Configure(500);
            foreach (var key in Environment.GetEnvironmentVariables().Keys.Cast<string>().ToArray())
            {
                if (key.StartsWith("OPS_", StringComparison.Ordinal) || key == "MODE" || key == "VERSION")
                {
                    Environment.SetEnvironmentVariable(key, null);
                }
            }
        }

        static void Assert(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        static void AssertEq<T>(T expected, T actual, string label)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
            {
                throw new Exception($"{label}: expected [{expected}] actual [{actual}]");
            }
        }

        // ---------------- pure unit tests ----------------

        static void TestParsing()
        {
            AssertEq(120, ServerLifecycle.ParseTimeoutSeconds(null), "null");
            AssertEq(120, ServerLifecycle.ParseTimeoutSeconds("abc"), "abc");
            AssertEq(55, ServerLifecycle.ParseTimeoutSeconds("abc", 55), "abc fallback");
            AssertEq(0, ServerLifecycle.ParseTimeoutSeconds("-5"), "negative");
            AssertEq(3600, ServerLifecycle.ParseTimeoutSeconds("99999"), "clamp high");
            AssertEq(45, ServerLifecycle.ParseTimeoutSeconds("45"), "normal");

            AssertEq("cfg", ServerLifecycle.ResolveInstanceId("cfg", "env", "pod", "host", "machine", 1), "instance configured");
            AssertEq("env", ServerLifecycle.ResolveInstanceId(null, "env", "pod", "host", "machine", 1), "instance env");
            AssertEq("pod", ServerLifecycle.ResolveInstanceId("", "", "pod", "host", "machine", 1), "instance pod");
            AssertEq("host", ServerLifecycle.ResolveInstanceId(null, null, null, "host", "machine", 1), "instance host");
            AssertEq("machine:7", ServerLifecycle.ResolveInstanceId(null, null, null, null, "machine", 7), "instance fallback");
        }

        static void TestOptionsEnv()
        {
            var options = new OpsKitOptions { EnvPrefix = "APP_", Version = "9.9.9", DefaultDrainTimeoutSeconds = 30 };
            ServerLifecycle.Configure(options);
            AssertEq("9.9.9", ServerLifecycle.Version, "version from options");
            AssertEq(30.0, ServerLifecycle.DefaultTimeout.TotalSeconds, "default timeout from options");
            AssertEq("local", options.ResolveMode(), "default mode");

            Environment.SetEnvironmentVariable("APP_DRAIN_TIMEOUT_SECONDS", "7");
            AssertEq(7.0, ServerLifecycle.DefaultTimeout.TotalSeconds, "timeout from prefixed env");
            Environment.SetEnvironmentVariable("OPS_DRAIN_TIMEOUT_SECONDS", "99");
            AssertEq(7.0, ServerLifecycle.DefaultTimeout.TotalSeconds, "other prefix ignored");

            Environment.SetEnvironmentVariable("APP_MODE", "staging");
            AssertEq("staging", options.ResolveMode(), "prefixed mode");
            Environment.SetEnvironmentVariable("MODE", "prod");
            AssertEq("staging", options.ResolveMode(), "prefixed mode wins over MODE");

            Environment.SetEnvironmentVariable("APP_MODE", null);
            Environment.SetEnvironmentVariable("APP_VERSION", "2.5.0");
            var options2 = new OpsKitOptions { EnvPrefix = "APP_" };
            ServerLifecycle.Configure(options2);
            AssertEq("prod", options2.ResolveMode(), "falls back to MODE");
            AssertEq("2.5.0", options2.ResolveVersion(), "version from prefixed env");

            Environment.SetEnvironmentVariable("APP_INSTANCE_ID", "app-1");
            ServerLifecycle.Configure(options);
            AssertEq("app-1", ServerLifecycle.InstanceId, "instance id from prefixed env");
        }

        static void TestLifecycleDrainFlow()
        {
            var options = new OpsKitOptions { Version = "2.0.0", DefaultDrainTimeoutSeconds = 5 };
            ServerLifecycle.Configure(options);
            var events = new List<string>();
            TimeSpan seenTimeout = default;
            var seenReason = string.Empty;

            ServerLifecycle.RegisterDrainHandler(async (timeout, reason) =>
            {
                seenTimeout = timeout;
                seenReason = reason;
                events.Add("drain-start");
                await Task.Delay(30);
                events.Add("drain-end");
            });
            ServerLifecycle.RegisterGracefulStopHandler(() =>
            {
                events.Add("graceful");
                return Task.CompletedTask;
            });
            ServerLifecycle.RegisterStoppingHandler(() =>
            {
                events.Add("stopping");
                return Task.CompletedTask;
            });
            ServerLifecycle.ConfigureShutdownCallback(() => events.Add("shutdown"));

            Assert(ServerLifecycle.IsRunning, "initial running");
            Assert(ServerLifecycle.IsReady, "initial ready");
            Assert(ServerLifecycle.BeginDrain("unit-test", TimeSpan.FromSeconds(3)), "first begin returns true");
            Assert(ServerLifecycle.IsDraining, "draining after begin");
            Assert(!ServerLifecycle.BeginDrain("again"), "second begin returns false");

            ServerLifecycle.WaitForDrainAsync().GetAwaiter().GetResult();

            AssertEq(string.Join(",", new[] { "drain-start", "drain-end", "graceful", "stopping", "shutdown" }), string.Join(",", events), "handler order");
            AssertEq(3.0, seenTimeout.TotalSeconds, "drain timeout");
            AssertEq("unit-test", seenReason, "drain reason");
            AssertEq(ServerLifecyclePhase.Stopping, ServerLifecycle.Phase, "phase after drain");
            AssertEq(1, ServerLifecycle.DrainCount, "drain count");
            Assert(ServerLifecycle.LastDrainDurationMs >= 0, "last drain duration recorded");
            Assert(ServerLifecycle.DeadlineUnix > 0, "deadline unix set");
            Assert(!ServerLifecycle.IsReady, "not ready after draining");

            ServerLifecycle.MarkStopped();
            AssertEq(ServerLifecyclePhase.Stopped, ServerLifecycle.Phase, "stopped");
        }

        static async Task TestLifecycleProbes()
        {
            var readyFlag = true;
            ServerLifecycle.Configure(new OpsKitOptions());
            ServerLifecycle.SetReadinessProbe(() => readyFlag);
            ServerLifecycle.SetLivenessProbe(() => true);
            Assert(ServerLifecycle.IsReady, "probe ready");
            readyFlag = false;
            Assert(!ServerLifecycle.IsReady, "probe not ready");
            AssertEq("readiness probe failed", ServerLifecycle.ReadinessFailureReason, "probe failure reason");

            ServerLifecycle.SetReadinessProbe(() => throw new InvalidOperationException("db down"));
            Assert(!ServerLifecycle.IsReady, "throwing probe not ready");
            Assert(ServerLifecycle.ReadinessFailureReason.Contains("db down"), "throwing probe reason");

            ServerLifecycle.SetLivenessProbe(() => false);
            Assert(!ServerLifecycle.IsLive, "liveness false");

            ServerLifecycle.SetLivenessProbe(null);
            ServerLifecycle.SetReadinessProbe(null);
            Assert(ServerLifecycle.IsReady, "no probe ready");

            ServerLifecycle.SetReadinessProbe(() => true);
            ServerLifecycle.BeginDrain("p", TimeSpan.FromMilliseconds(10));
            await ServerLifecycle.WaitForDrainAsync();
            AssertEq("lifecycle=Stopping", ServerLifecycle.ReadinessFailureReason, "not ready reason after drain");
        }

        static async Task TestLifecycleDrainException()
        {
            var shutdownCalled = false;
            ServerLifecycle.Configure(new OpsKitOptions());
            ServerLifecycle.RegisterDrainHandler((_, _) => throw new InvalidOperationException("boom"));
            ServerLifecycle.ConfigureShutdownCallback(() => shutdownCalled = true);
            ServerLifecycle.BeginDrain("err", TimeSpan.Zero);
            await ServerLifecycle.WaitForDrainAsync();
            Assert(shutdownCalled, "shutdown callback still invoked after drain exception");
            AssertEq(ServerLifecyclePhase.Stopping, ServerLifecycle.Phase, "reached stopping");
        }

        static void TestAdminAuthDefault()
        {
            var parsed = AdminAuth.ParseAccounts("alice:1,bob:2;carol:3\nbad,x:,dave:4");
            AssertEq(4, parsed.Count, "parsed account count");
            AssertEq("1", parsed["alice"], "alice");
            AssertEq("3", parsed["carol"], "carol");
            AssertEq("4", parsed["dave"], "dave");

            var auth = AdminAuth.FromEnvironment(new OpsKitOptions());
            Assert(!auth.Disabled, "default local enabled");
            Assert(auth.UsesDefaultAccount, "uses default account");
            AssertEq("admin", string.Join(",", auth.Users), "default user");

            string user;
            AssertEq(AdminAuthResult.Ok, auth.Authenticate(Basic("admin", "admin123"), out user), "default creds ok");
            AssertEq("admin", user, "default user name");
            AssertEq(AdminAuthResult.Missing, auth.Authenticate(null, out _), "missing header");
            AssertEq(AdminAuthResult.Invalid, auth.Authenticate(Basic("admin", "wrong"), out _), "wrong password");
            AssertEq(AdminAuthResult.Invalid, auth.Authenticate(Basic("nobody", "admin123"), out _), "unknown user");
            AssertEq(AdminAuthResult.Invalid, auth.Authenticate("Bearer xyz", out _), "wrong scheme");
            AssertEq(AdminAuthResult.Invalid, auth.Authenticate("Basic !!!notbase64", out _), "bad base64");
            AssertEq(AdminAuthResult.Invalid, auth.Authenticate("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("nocolon")), out _), "no colon");
        }

        static void TestAdminAuthProdAndExplicit()
        {
            Environment.SetEnvironmentVariable("OPS_MODE", "prod");
            var prodNoAccounts = AdminAuth.FromEnvironment(new OpsKitOptions());
            Assert(prodNoAccounts.Disabled, "prod without accounts disabled");
            Assert(prodNoAccounts.IsProd, "is prod");
            AssertEq(0, prodNoAccounts.Users.Count, "no users in disabled prod");

            Environment.SetEnvironmentVariable("OPS_ADMIN_ACCOUNTS", "ops:s3cr3t,viewer:view");
            var prodWithAccounts = AdminAuth.FromEnvironment(new OpsKitOptions());
            Assert(!prodWithAccounts.Disabled, "prod with accounts enabled");
            Assert(!prodWithAccounts.UsesDefaultAccount, "prod explicit no default");
            AssertEq("ops,viewer", string.Join(",", prodWithAccounts.Users), "prod users");
            AssertEq(AdminAuthResult.Ok, prodWithAccounts.Authenticate(Basic("ops", "s3cr3t"), out var u), "ops ok");
            AssertEq("ops", u, "ops user");
            AssertEq(AdminAuthResult.Invalid, prodWithAccounts.Authenticate(Basic("ops", "view"), out _), "cross password rejected");

            Environment.SetEnvironmentVariable("OPS_ADMIN_ACCOUNTS", null);
            Environment.SetEnvironmentVariable("OPS_ADMIN_USER", "root");
            Environment.SetEnvironmentVariable("OPS_ADMIN_PASSWORD", "pw");
            var fromUserPass = AdminAuth.FromEnvironment(new OpsKitOptions());
            Assert(!fromUserPass.Disabled, "user/pass enabled");
            AssertEq("root", string.Join(",", fromUserPass.Users), "user/pass user");
            AssertEq(AdminAuthResult.Ok, fromUserPass.Authenticate(Basic("root", "pw"), out _), "user/pass ok");

            Environment.SetEnvironmentVariable("OPS_ADMIN_DISABLE", "1");
            Assert(AdminAuth.FromEnvironment(new OpsKitOptions()).Disabled, "explicit disable");

            Environment.SetEnvironmentVariable("OPS_ADMIN_DISABLE", null);
            Environment.SetEnvironmentVariable("OPS_ADMIN_USER", null);
            Environment.SetEnvironmentVariable("OPS_ADMIN_PASSWORD", null);
            Environment.SetEnvironmentVariable("OPS_MODE", "local");
            var noFallback = AdminAuth.FromEnvironment(new OpsKitOptions { AllowDefaultAdminAccountInNonProd = false });
            Assert(noFallback.Disabled, "fallback disabled in non prod when option off");
        }

        static string Basic(string user, string pass)
        {
            return "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + pass));
        }

        static void TestAuditLog()
        {
            AdminAuditLog.Configure(3);
            for (var i = 1; i <= 4; i++)
            {
                AdminAuditLog.Add("u", "1.2.3.4", "act" + i, "target" + i, new string('x', 2500), true, new string('y', 1500));
            }

            var all = AdminAuditLog.Snapshot(100);
            AssertEq(3, all.Count, "ring capacity");
            AssertEq("act4", all[0].Action, "newest first");
            AssertEq("act2", all[2].Action, "oldest kept");
            AssertEq(2000, all[0].Args.Length, "args truncated");
            AssertEq(1000, all[0].Message.Length, "message truncated");

            var limited = AdminAuditLog.Snapshot(1);
            AssertEq(1, limited.Count, "limit");
            AssertEq("act4", limited[0].Action, "limit newest");
        }

        static void TestMetrics()
        {
            ServerLifecycle.Configure(new OpsKitOptions { Version = "1.2.3", InstanceId = "inst-1" });
            OpsMetrics.RegisterGauge("custom_rooms", "Current rooms", () => 42.5);
            OpsMetrics.RegisterGauge("custom_nan", "NaN gauge", () => null);
            var text = OpsMetrics.RenderPrometheus();
            Assert(text.Contains("opskit_server_info{version=\"1.2.3\",instance=\"inst-1\"} 1"), "server_info metric");
            Assert(text.Contains("# HELP opskit_custom_rooms Current rooms"), "custom help");
            Assert(text.Contains("opskit_custom_rooms 42.5"), "custom value");
            Assert(text.Contains("opskit_custom_nan NaN"), "nan gauge");
            Assert(text.Contains("opskit_server_lifecycle_state{state=\"Running\"} 1"), "lifecycle metric");
            Assert(text.Contains("opskit_server_ready 1"), "ready metric");
            Assert(text.Contains("opskit_http_active_requests 0"), "http active initial 0");
            Assert(text.Contains("opskit_drain_last_duration_seconds NaN"), "drain duration nan initially");
            Assert(!OpsMetrics.UnregisterGauge("nope"), "unregister missing");
            Assert(OpsMetrics.UnregisterGauge("custom_rooms"), "unregister existing");
            Assert(!OpsMetrics.RenderPrometheus().Contains("opskit_custom_rooms"), "gauge removed");

            ServerLifecycle.Configure(new OpsKitOptions { Version = "1.2.3", InstanceId = "inst-1", MetricPrefix = "svc_" });
            Assert(OpsMetrics.RenderPrometheus().Contains("svc_server_info{version=\"1.2.3\",instance=\"inst-1\"} 1"), "custom prefix");
        }

        // ---------------- HTTP integration tests ----------------

        sealed class TestHost : IAsyncDisposable
        {
            public WebApplication App = null!;
            public HttpClient Client = null!;

            public async ValueTask DisposeAsync()
            {
                Client?.Dispose();
                if (App != null)
                {
                    try
                    {
                        using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(2));
                        await App.StopAsync(cts.Token);
                    }
                    catch { }
                    try { await App.DisposeAsync(); } catch { }
                }
            }
        }

        static async Task<TestHost> StartHost(Action<IApplicationBuilder, OpsKitAdminRegistry>? configure = null, Action<OpsKitOptions>? configureOptions = null, Action<WebApplication>? mapApp = null)
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var app = builder.Build();

            var options = new OpsKitOptions { Version = "1.2.3", InstanceId = "inst-1", Title = "Test Admin" };
            configureOptions?.Invoke(options);
            app.UseOpsKit(options, registry =>
            {
                registry.MapGet("rooms", _ => new { count = 2 }, "房间列表");
                registry.MapPost("broadcast", (_, body) => new
                {
                    ok = true,
                    text = body?["text"]?.GetValue<string>() ?? string.Empty,
                }, "全服广播");
                registry.MapPost("boom", (_, _) => throw new InvalidOperationException("boom"), "异常接口");
                registry.MapGet("bad", ctx =>
                {
                    ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return new { ok = false, message = "bad request" };
                }, "自定义 400");
                configure?.Invoke(app, registry);
            });

            app.MapGet("/ping", () => "pong");
            mapApp?.Invoke(app);
            await app.StartAsync();

            var server = app.Services.GetRequiredService<IServer>();
            var address = server.Features.Get<IServerAddressesFeature>()!.Addresses.First();
            var client = new HttpClient { BaseAddress = new Uri(address) };
            return new TestHost { App = app, Client = client };
        }

        static async Task<(HttpStatusCode Status, string Body, HttpResponseMessage Response)> Send(HttpClient client, HttpMethod method, string path, string? body = null, string? basic = null)
        {
            var request = new HttpRequestMessage(method, path);
            if (body != null)
            {
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            }

            if (basic != null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(basic)));
            }

            var response = await client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            return (response.StatusCode, text, response);
        }

        static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

        static async Task TestHttpEndpoints()
        {
            await using var host = await StartHost();
            var c = host.Client;

            var health = await Send(c, HttpMethod.Get, "/healthCheck");
            AssertEq(HttpStatusCode.OK, health.Status, "health status");
            AssertEq("ok", Json(health.Body).GetProperty("status").GetString(), "health body");

            var ready = await Send(c, HttpMethod.Get, "/ready");
            AssertEq(HttpStatusCode.OK, ready.Status, "ready status");
            Assert(Json(ready.Body).GetProperty("ready").GetBoolean(), "ready true");

            var version = await Send(c, HttpMethod.Get, "/version");
            AssertEq(HttpStatusCode.OK, version.Status, "version status");
            AssertEq("1.2.3", Json(version.Body).GetProperty("version").GetString(), "version value");
            AssertEq("inst-1", Json(version.Body).GetProperty("instance").GetString(), "version instance");

            var metrics = await Send(c, HttpMethod.Get, "/metrics");
            AssertEq(HttpStatusCode.OK, metrics.Status, "metrics status");
            Assert(metrics.Body.Contains("opskit_server_info"), "metrics content");

            var noMethod = await Send(c, HttpMethod.Post, "/healthCheck");
            AssertEq(HttpStatusCode.MethodNotAllowed, noMethod.Status, "health post 405");

            var ping = await Send(c, HttpMethod.Get, "/ping");
            AssertEq(HttpStatusCode.OK, ping.Status, "passthrough status");
            AssertEq("pong", ping.Body, "passthrough body");

            // admin auth
            var noAuth = await Send(c, HttpMethod.Get, "/admin");
            AssertEq(HttpStatusCode.Unauthorized, noAuth.Status, "admin no auth 401");
            Assert(noAuth.Response.Headers.WwwAuthenticate.ToString().StartsWith("Basic realm="), "www-authenticate header");

            var badAuth = await Send(c, HttpMethod.Get, "/admin", basic: "admin:wrong");
            AssertEq(HttpStatusCode.Unauthorized, badAuth.Status, "admin bad auth 401");

            var page = await Send(c, HttpMethod.Get, "/admin", basic: "admin:admin123");
            AssertEq(HttpStatusCode.OK, page.Status, "admin page 200");
            Assert(page.Body.Contains("<title>Test Admin</title>"), "admin page title");
            Assert(page.Response.Content.Headers.ContentType!.MediaType == "text/html", "admin page content type");

            var overview = await Send(c, HttpMethod.Get, "/admin/api/overview", basic: "admin:admin123");
            AssertEq(HttpStatusCode.OK, overview.Status, "overview 200");
            var ov = Json(overview.Body);
            AssertEq("Running", ov.GetProperty("lifecycle").GetProperty("state").GetString(), "overview state");
            AssertEq("local", ov.GetProperty("server").GetProperty("mode").GetString(), "overview mode");
            Assert(ov.GetProperty("process").GetProperty("pid").GetInt32() > 0, "overview pid");
            Assert(ov.TryGetProperty("http", out _), "overview http");
            Assert(ov.TryGetProperty("routes", out var routesEl) && routesEl.GetArrayLength() == 4, "overview routes");

            var status = await Send(c, HttpMethod.Get, "/admin/api/lifecycle/status", basic: "admin:admin123");
            AssertEq(HttpStatusCode.OK, status.Status, "lifecycle status 200");
            AssertEq("Running", Json(status.Body).GetProperty("state").GetString(), "lifecycle status state");

            var routes = await Send(c, HttpMethod.Get, "/admin/api/routes", basic: "admin:admin123");
            Assert(routes.Body.Contains("\"rooms\"") && routes.Body.Contains("\"broadcast\""), "routes list");

            var rooms = await Send(c, HttpMethod.Get, "/admin/api/rooms", basic: "admin:admin123");
            AssertEq(HttpStatusCode.OK, rooms.Status, "custom GET 200");
            AssertEq(2, Json(rooms.Body).GetProperty("count").GetInt32(), "custom GET body");

            var broadcast = await Send(c, HttpMethod.Post, "/admin/api/broadcast?target=all", body: "{\"text\":\"hello\"}", basic: "admin:admin123");
            AssertEq(HttpStatusCode.OK, broadcast.Status, "custom POST 200");
            var bc = Json(broadcast.Body);
            Assert(bc.GetProperty("ok").GetBoolean(), "custom POST ok");
            AssertEq("hello", bc.GetProperty("text").GetString(), "custom POST echo");

            var badJson = await Send(c, HttpMethod.Post, "/admin/api/broadcast", body: "{bad", basic: "admin:admin123");
            AssertEq(HttpStatusCode.BadRequest, badJson.Status, "invalid json 400");

            var boom = await Send(c, HttpMethod.Post, "/admin/api/boom", body: "{}", basic: "admin:admin123");
            AssertEq(HttpStatusCode.InternalServerError, boom.Status, "route exception 500");
            Assert(boom.Body.Contains("boom"), "route exception message");

            var bad = await Send(c, HttpMethod.Get, "/admin/api/bad", basic: "admin:admin123");
            AssertEq(HttpStatusCode.BadRequest, bad.Status, "custom handler status 400 honored");
            Assert(bad.Body.Contains("bad request"), "custom handler 400 body");

            var missing = await Send(c, HttpMethod.Get, "/admin/api/nope", basic: "admin:admin123");
            AssertEq(HttpStatusCode.NotFound, missing.Status, "unknown custom route 404");

            var audit = await Send(c, HttpMethod.Get, "/admin/api/audit?limit=10", basic: "admin:admin123");
            AssertEq(HttpStatusCode.OK, audit.Status, "audit 200");
            var entries = Json(audit.Body).GetProperty("entries");
            AssertEq(2, entries.GetArrayLength(), "audit entries count (broadcast + boom)");
            AssertEq("boom", entries[0].GetProperty("action").GetString(), "audit newest");
            Assert(!entries[0].GetProperty("ok").GetBoolean(), "audit fail flag");
            AssertEq("broadcast", entries[1].GetProperty("action").GetString(), "audit older");
            AssertEq("all", entries[1].GetProperty("target").GetString(), "audit target from query");
            Assert(entries[1].GetProperty("args").GetString()!.Contains("hello"), "audit args body");
            AssertEq("admin", entries[1].GetProperty("user").GetString(), "audit user");

            // GET on POST-only custom route -> 404 (method mismatch)
            var wrongMethod = await Send(c, HttpMethod.Get, "/admin/api/broadcast", basic: "admin:admin123");
            AssertEq(HttpStatusCode.NotFound, wrongMethod.Status, "custom route method mismatch 404");

            // lifecycle drain via admin
            var drain = await Send(c, HttpMethod.Post, "/admin/api/lifecycle/drain?timeoutSec=5&reason=test-drain", basic: "admin:admin123");
            AssertEq(HttpStatusCode.OK, drain.Status, "admin drain 200");
            var drainJson = Json(drain.Body);
            Assert(drainJson.GetProperty("ok").GetBoolean(), "admin drain ok");
            Assert(drainJson.GetProperty("started").GetBoolean(), "admin drain started");
            AssertEq("test-drain", drainJson.GetProperty("reason").GetString(), "admin drain reason");
            AssertEq(5.0, drainJson.GetProperty("timeoutSeconds").GetDouble(), "admin drain timeout");
            await ServerLifecycle.WaitForDrainAsync();
            Assert(ServerLifecycle.Phase is ServerLifecyclePhase.Stopping or ServerLifecyclePhase.Stopped, "lifecycle advanced");

            var readyAfter = await Send(c, HttpMethod.Get, "/ready");
            AssertEq(HttpStatusCode.ServiceUnavailable, readyAfter.Status, "ready 503 after drain");
            Assert(!Json(readyAfter.Body).GetProperty("ready").GetBoolean(), "ready false after drain");
            AssertEq("lifecycle=Stopping", Json(readyAfter.Body).GetProperty("reason").GetString(), "ready reason after drain");

            var healthAfter = await Send(c, HttpMethod.Get, "/healthCheck");
            AssertEq(HttpStatusCode.OK, healthAfter.Status, "liveness still ok after drain");

            var drainAgain = await Send(c, HttpMethod.Post, "/admin/api/lifecycle/drain", basic: "admin:admin123");
            Assert(!Json(drainAgain.Body).GetProperty("started").GetBoolean(), "second drain started=false");

            var auditAfter = await Send(c, HttpMethod.Get, "/admin/api/audit?limit=10", basic: "admin:admin123");
            var auditEntries = Json(auditAfter.Body).GetProperty("entries");
            AssertEq("lifecycleDrain", auditEntries[0].GetProperty("action").GetString(), "drain audit action");
        }

        static async Task TestHttpLifecycle()
        {
            var shutdownCalled = 0;
            ServerLifecycle.ConfigureShutdownCallback(() => System.Threading.Interlocked.Increment(ref shutdownCalled));

            await using var host = await StartHost();
            var c = host.Client;

            // loopback internal drain
            var internalDrain = await Send(c, HttpMethod.Post, "/internal/drain?timeoutSec=2&reason=prestop");
            AssertEq(HttpStatusCode.OK, internalDrain.Status, "internal drain 200");
            var dj = Json(internalDrain.Body);
            Assert(dj.GetProperty("started").GetBoolean(), "internal drain started");
            AssertEq("prestop", dj.GetProperty("reason").GetString(), "internal drain reason");
            await ServerLifecycle.WaitForDrainAsync();
            AssertEq(1, shutdownCalled, "shutdown callback invoked");

            var ready = await Send(c, HttpMethod.Get, "/ready");
            AssertEq(HttpStatusCode.ServiceUnavailable, ready.Status, "ready 503 after internal drain");

            var getDrain = await Send(c, HttpMethod.Get, "/internal/drain");
            AssertEq(HttpStatusCode.MethodNotAllowed, getDrain.Status, "internal drain GET 405");
        }

        static async Task TestHttpLifecycleShutdownBody()
        {
            var shutdownCalled = 0;
            ServerLifecycle.ConfigureShutdownCallback(() => System.Threading.Interlocked.Increment(ref shutdownCalled));
            await using var host = await StartHost();
            var c = host.Client;
            var r = await Send(c, HttpMethod.Post, "/internal/shutdown", body: "{\"timeoutSec\":3,\"reason\":\"body-reason\"}");
            AssertEq(HttpStatusCode.OK, r.Status, "internal shutdown 200");
            var j = Json(r.Body);
            AssertEq("body-reason", j.GetProperty("reason").GetString(), "shutdown body reason");
            AssertEq(3.0, j.GetProperty("timeoutSeconds").GetDouble(), "shutdown body timeout");
            await ServerLifecycle.WaitForDrainAsync();
            AssertEq(1, shutdownCalled, "shutdown callback invoked");
        }

        static async Task TestDisabledAdmin()
        {
            Environment.SetEnvironmentVariable("OPS_ADMIN_DISABLE", "1");
            await using var host = await StartHost();
            var c = host.Client;
            var admin = await Send(c, HttpMethod.Get, "/admin");
            AssertEq(HttpStatusCode.NotFound, admin.Status, "disabled admin 404");
            var api = await Send(c, HttpMethod.Get, "/admin/api/overview", basic: "admin:admin123");
            AssertEq(HttpStatusCode.NotFound, api.Status, "disabled admin api 404");
            var health = await Send(c, HttpMethod.Get, "/healthCheck");
            AssertEq(HttpStatusCode.OK, health.Status, "health still works when admin disabled");
        }

        static async Task TestHttpReadiness()
        {
            var ready = false;
            ServerLifecycle.SetReadinessProbe(() => ready);
            await using var host = await StartHost();
            var c = host.Client;
            var r1 = await Send(c, HttpMethod.Get, "/ready");
            AssertEq(HttpStatusCode.ServiceUnavailable, r1.Status, "probe false 503");
            AssertEq("readiness probe failed", Json(r1.Body).GetProperty("reason").GetString(), "probe false reason");
            ready = true;
            var r2 = await Send(c, HttpMethod.Get, "/ready");
            AssertEq(HttpStatusCode.OK, r2.Status, "probe true 200");
        }
    }
}
