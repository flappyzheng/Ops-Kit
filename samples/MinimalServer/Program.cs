using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using OpsKit;
using OpsKit.AspNetCore;

// OpsKit 最小接入示例：
//   dotnet run --project samples/MinimalServer
//   open http://127.0.0.1:3000/admin  (非生产默认 admin / admin123)
//   curl http://127.0.0.1:3000/healthCheck /ready /version /metrics

var port = Environment.GetEnvironmentVariable("HTTP_PORT");
if (string.IsNullOrWhiteSpace(port)) port = "3000";

var builder = WebApplication.CreateBuilder(args);
if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")))
{
    builder.WebHost.UseUrls("http://0.0.0.0:" + port);
}

var app = builder.Build();

// 1) 注册退出回调：排空完成后取消等待，主流程停止 Host 并退出。
var exit = new CancellationTokenSource();
ServerLifecycle.ConfigureShutdownCallback(() => exit.Cancel());

// 2) 注册业务排空逻辑：发公告、刷盘、等房间结束都放这里（参数：超时、原因）。
ServerLifecycle.RegisterDrainHandler(async (timeout, reason) =>
{
    Console.WriteLine($"[MinimalServer] 开始排空 reason={reason} timeout={timeout.TotalSeconds:0}s");
    await Task.Delay(300);
    Console.WriteLine("[MinimalServer] 排空处理完成");
});

// 3) 一行接入：/healthCheck /ready /version /metrics /internal/drain /internal/shutdown + /admin 管理端。
app.UseOpsKit(new OpsKitOptions { Title = "MinimalServer · OpsKit Admin" }, registry =>
{
    registry.MapGet("time", _ => new { now = DateTime.UtcNow.ToString("O") }, "服务器当前时间");
    registry.MapPost("echo", (_, body) => new { ok = true, echo = body }, "回显请求体（演示审计）");
});

// 4) 你的业务路由。
app.MapGet("/", () => "Hello OpsKit");

// 5) SIGTERM / SIGINT 统一走排空流程（容器/K8s 删除 Pod、docker stop、Ctrl+C）。
using var signals = OpsKitHostExtensions.RegisterOpsKitSignals();

await app.StartAsync();
Console.WriteLine($"[MinimalServer] listening on http://0.0.0.0:{port}  admin: http://127.0.0.1:{port}/admin");

try
{
    await Task.Delay(Timeout.Infinite, exit.Token);
}
catch (OperationCanceledException)
{
}

ServerLifecycle.MarkStopped();
await app.StopAsync();
Console.WriteLine("[MinimalServer] stopped");
