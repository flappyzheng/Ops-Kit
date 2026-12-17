# OpsKit 接入指南

## 1. ASP.NET Core 最小 API（推荐，见 `samples/MinimalServer`）

```xml
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>disable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include=".../OpsKit/src/OpsKit.AspNetCore/OpsKit.AspNetCore.csproj" />
  </ItemGroup>
</Project>
```

```csharp
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using OpsKit;
using OpsKit.AspNetCore;

var port = Environment.GetEnvironmentVariable("HTTP_PORT") ?? "3000";
var builder = WebApplication.CreateBuilder(args);
if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")))
    builder.WebHost.UseUrls("http://0.0.0.0:" + port);

var app = builder.Build();
var exit = new CancellationTokenSource();
ServerLifecycle.ConfigureShutdownCallback(() => exit.Cancel());

ServerLifecycle.RegisterDrainHandler(async (timeout, reason) =>
{
    // 通知在线玩家 / 刷盘 / 等待房间结束；必须尊重传入的 timeout
});

app.UseOpsKit(new OpsKitOptions { Title = "My Server Admin" }, registry =>
{
    registry.MapGet("health/db", _ => new { ok = true }, "数据库状态");
    registry.MapPost("announce", (_, body) => new { ok = true }, "发公告");
});

app.MapGet("/", () => "hello");

using var signals = OpsKitHostExtensions.RegisterOpsKitSignals();
await app.StartAsync();
try { await Task.Delay(Timeout.Infinite, exit.Token); } catch (OperationCanceledException) { }
ServerLifecycle.MarkStopped();
await app.StopAsync();
```

要点：

- `UseOpsKit` 必须在 `UseRouting/UseEndpoints`（即 `MapGet` 生成的端点）之前调用；它不消费业务请求，会原样交给 `next`。
- 不需要 `builder.Services.AddOpsKit()`（无 DI 注册）。中间件实例通过 `UseMiddleware` 传入 `options`/`auth`/`registry`。
- 端口：`ASPNETCORE_URLS` 环境变量优先；容器模板里默认 `http://0.0.0.0:3000`。

## 2. 用 `app.RunAsync()` 的写法

```csharp
var app = builder.Build();
ServerLifecycle.ConfigureShutdownCallback(() => app.Lifetime.StopApplication());
ServerLifecycle.RegisterDrainHandler(async (timeout, reason) => { await Task.Delay(200); });
app.UseOpsKit();
using var signals = OpsKitHostExtensions.RegisterOpsKitSignals();
app.Lifetime.ApplicationStopping.Register(() => ServerLifecycle.MarkStopped());
await app.RunAsync();
```

注意：`ConfigureShutdownCallback` 必须在 `UseOpsKit` 之后不会被覆盖（`UseOpsKit` 不会改动它）；`app.Lifetime.StopApplication()` 触发 Host 正常停止，`RunAsync` 返回。

## 3. Fantasy Web Scene / 已有 ASP.NET Core 管线

`OpsKitMiddleware` 只依赖 `Microsoft.AspNetCore.Http.HttpContext` 与 `RequestDelegate`，可以直接挂到任何 `IApplicationBuilder`：

```csharp
// 例：Fantasy 的 Web Scene 启动回调中
app.UseOpsKit(new OpsKitOptions
{
    EnvPrefix = "RR_",                 // 复用原有 RR_ 环境变量
    MetricPrefix = "rr_",              // 复用原指标名
    Title = "RollsRoyce Admin",
}, registry =>
{
    registry.MapGet("rooms", ctx => roomsSnapshot(), "房间列表");
    registry.MapPost("sessions/kick", (ctx, body) => Kick(body), "踢下线");
});
// 旧项目若把 admin 和探针拆成两个端口，可在两个 Host 上分别 use 同一个 registry（或只把 OpsKit 挂主端口）。
```

- 原有 `RR_DRAIN_TIMEOUT_SECONDS`、`RR_MODE`、`RR_ADMIN_ACCOUNTS`、`RR_ADMIN_USER/PASSWORD`、`RR_ADMIN_DISABLE`、`RR_INSTANCE_ID`、`RR_VERSION`（或 `RR_SERVER_VERSION` 可由业务自己塞进 `OpsKitOptions.Version`）等变量无需改名。
- 业务自己的 `ServerLifecycle` 兼容层：旧代码若已有自己的 `ServerLifecycle`，可让旧方法转发到 OpsKit 的 `ServerLifecycle.BeginDrain` / `RegisterDrainHandler`，或直接替换调用点。
- 若业务与 Game 场景线程交互（如统计在线人数/房间），在管理接口回调里用原有线程安全手段/超时抓取，拿不到返回 `null`（指标输出 `NaN`）。

## 4. 纯控制台 / 非 ASP.NET 进程（只用 Core）

```csharp
using OpsKit;

ServerLifecycle.Configure(new OpsKitOptions { Version = "1.0.0", InstanceId = "worker-1" });
ServerLifecycle.ConfigureShutdownCallback(() => cts.Cancel());
ServerLifecycle.RegisterDrainHandler(async (timeout, reason) =>
{
    await StopAcceptingNewJobs();
    await WaitRunningJobs(TimeSpan.FromSeconds(Math.Min(timeout.TotalSeconds, 30)));
});
using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; ServerLifecycle.BeginDrain("sigterm"); });
// 或直接复用 RegisterOpsKitSignals（在 OpsKit.AspNetCore，但本质只依赖 .NET 运行时）
```

进程没有任何 HTTP 管线时，`/healthCheck` 等不存在；如需对外暴露探针/管理端，可另起一个极简 `WebApplication` 只调 `UseOpsKit`，共享同一进程的 `ServerLifecycle`。

## 5. 环境变量与账号配置

```bash
# 本地（非生产）：不配账号也能用 admin/admin123（启动日志告警）
OPS_MODE=local ASPNETCORE_URLS=http://127.0.0.1:3000 dotnet MyServer.dll

# 生产：必须显式配账号，否则 /admin 404
OPS_MODE=prod OPS_ADMIN_ACCOUNTS='ops:Str0ngPass,viewer:readonly' OPS_VERSION=v1.2.3 dotnet MyServer.dll

# 或单账号：
OPS_MODE=prod OPS_ADMIN_USER=ops OPS_ADMIN_PASSWORD=Str0ngPass dotnet MyServer.dll

# 彻底禁用管理端（探针/指标不受影响）：
OPS_ADMIN_DISABLE=1 dotnet MyServer.dll
```

- `mode` 不是 `prod` 时都算非生产（`local`/`staging`/`test` 等）。
- 想关闭非生产的默认账号回落：`new OpsKitOptions { AllowDefaultAdminAccountInNonProd = false }`。
- 用代码显式指定账号：`new AdminAuth(disabled: false, isProd: true, mode: "prod", usesDefaultAccount: false, accounts: new Dictionary<string,string> { ["ops"] = "pw" }, realm: "Admin")`，但注意 `UseOpsKit` 只接受 `OpsKitOptions`，自定义 `AdminAuth` 需直接构造 `OpsKitMiddleware` 并 `app.UseMiddleware<OpsKitMiddleware>(options, auth, registry)`。

## 6. 探针（依赖检查）

```csharp
var db = new DbHealth(); // 你自己的依赖探针
ServerLifecycle.SetReadinessProbe(() => db.CanServe());   // false/异常 → /ready 503，原因写进 /ready JSON 的 reason
ServerLifecycle.SetLivenessProbe(() => true);             // 默认 true；一般不挂重依赖，避免误杀
```

- 探针每次 `/ready`/`/healthCheck` 请求都会调用一次，请保证快且有超时/缓存（例如缓存 1~2 秒）。
- 进入 Draining 后 `/ready` 无条件 503，不再调用 readiness 探针。

## 7. 自定义管理接口

```csharp
registry.MapGet("players/online", ctx =>
{
    var user = ctx.Items[OpsKitMiddleware.AdminUserItemKey] as string; // 当前管理员
    return new { count = players.OnlineCount, requestedBy = user };
}, "在线人数");

registry.MapPost("player/grant", (ctx, body) =>
{
    var uid = body?["uid"]?.GetValue<string>() ?? "";
    var itemId = body?["itemId"]?.GetValue<int>() ?? 0;
    var num = body?["num"]?.GetValue<int>() ?? 1;
    players.Grant(uid, itemId, num);
    return new { ok = true, uid, itemId, num };
}, "发奖");

registry.MapGet("rooms", _ => roomsJson, "房间列表（已是 JSON 文本时原样返回）");
```

- 参数只能从 query（`ctx.Request.Query`）或 POST JSON body 拿，path 本身不支持 `{id}` 占位符。
- 想让某个 POST 在审计里带目标：调用 URL 加 `?target=<id>`，如 `/admin/api/player/grant?target=uid123`。
- 长耗时/阻塞操作请用 `MapPostAsync`/`MapGetAsync`，并在内部 `await` 或切线程，避免阻塞请求线程。
- 接口抛异常：返回 500 `{ok:false,message}` 并写错误日志；POST 同时记一条失败审计。

## 8. 业务指标

```csharp
OpsMetrics.RegisterGauge("players_online", "在线玩家数", () => players.OnlineCount);
OpsMetrics.RegisterGauge("rooms_active", "活跃房间数", () => Volatile.Read(ref _rooms));
OpsMetrics.RegisterGauge("db_ok", "数据库可用(1/0)", () => db.Ok ? 1 : 0);
```

- 指标名 `[a-zA-Z_:][a-zA-Z0-9_:]*`；不要把 label 写进 name（Gauge 无 label）。
- 需要多维度（按房间类型等）时，可在回调里返回总值，或扩展 `OpsMetrics` 输出（自行拼 Prometheus 文本）。

## 9. 日志

`OpsLog.Info/Warning/Error` 默认写 Console；接 NLog/Serilog 时：

```csharp
OpsLog.Info = msg => nlog.Info(msg);
OpsLog.Warning = msg => nlog.Warn(msg);
OpsLog.Error = msg => nlog.Error(msg);
```

启动时会打印 `[OpsKit] 管理端已启用 ...` / 默认账号告警 / 已禁用说明；排空过程打印 `[Lifecycle] 进入 Draining ...`、`排空完成 ... 耗时 Xms`、`[Admin] audit ...`。
