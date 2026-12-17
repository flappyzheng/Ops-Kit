---
name: opskit
description: OpsKit 是任意 .NET 服务即插即用的管理端 + 优雅发布（生命周期排空）+ 健康探针 + Prometheus 指标 + K8s 发布模板/脚本工具包（OpsKit.Core netstandard2.1 + OpsKit.AspNetCore net10.0）。核心 API：UseOpsKit()、ServerLifecycle、BeginDrain、RegisterDrainHandler、RegisterOpsKitSignals、AdminAuth、AdminAuditLog、OpsMetrics.RegisterGauge、/healthCheck /ready /version /metrics /internal/drain /internal/shutdown /admin。只要项目引用 OpsKit，或代码里出现 UseOpsKit、ServerLifecycle、OpsKitOptions、OpsKitAdminRegistry、/internal/drain、opskit_server_ready，或用户提到优雅发布/优雅停机/排空/drain、管理端/admin 面板、健康探针、K8s 滚动/蓝绿发布、preStop、Prometheus 指标，就使用这个 skill——包括安装接入、写排空回调、加管理端接口、配置账号与审计、生成 Dockerfile/K8s 清单、编写发布运维脚本、排查探针/401/404/退出异常。
---

# OpsKit

OpsKit 把「管理端 + 优雅发布 + 探针 + 指标 + 部署套件」打包成一个仓库、按需引用：

- **`OpsKit.Core`**（`src/OpsKit.Core`，netstandard2.1，零依赖）：`ServerLifecycle` 状态机、`AdminAuth`、`AdminAuditLog`、`OpsMetrics`、`ProcessMetrics`、`OpsKitOptions`。任何 .NET 进程（含非 ASP.NET）都可用。
- **`OpsKit.AspNetCore`**（`src/OpsKit.AspNetCore`，net10.0）：一行 `app.UseOpsKit(...)` 接入全部 HTTP 接口与内嵌管理面板，`RegisterOpsKitSignals()` 接管 SIGTERM/SIGINT。
- **`deploy/`**：Dockerfile 模板、K8s 滚动/蓝绿清单、Prometheus 抓取与告警、CI 示例、`admin-ops.sh` / `rolling-release.sh` / `bluegreen-release.sh` / `local-smoke.sh` / `release.sh`。
- **`samples/MinimalServer`**、**`tests/OpsKit.Verify`**。

细节按第 9 节索引读 `references/`。

## 1. 思维模型（先记住这 7 条）

1. **三条入口，一套排空**：`SIGTERM/SIGINT`、K8s preStop 的 `POST /internal/drain`、管理端 `POST /admin/api/lifecycle/drain|shutdown` 都调用 `ServerLifecycle.BeginDrain`。重复调用只生效一次（返回 `false`）。
2. **阶段流转**：`Running → Draining → Stopping → Stopped`。进入 Draining 后 `/ready` 立即 503；`/healthCheck` 仍 200（liveness 不代表可接流）。
3. **回调顺序**：drain handler（业务收尾，保护时间 = `timeout + 10s`，异常/超时仍继续）→ graceful stop handlers（停监听、等在途 HTTP 归零；`UseOpsKit` 自动注册最多等 5s）→ stopping handlers → shutdown callback（取消 Host）→ 宿主退出前 `ServerLifecycle.MarkStopped()`。
4. **一行接入**：`app.UseOpsKit(options, registry => ...)`；之后 `app.RunAsync()` 或自己管 start/stop 均可。中间件不依赖 Endpoint Routing/MVC，Fantasy Web Scene、WebApplication、手写 `app.Use` 管线都能挂。
5. **账号安全默认值**：非生产未配置账号回落到 `admin/admin123`（启动告警）；`mode=prod` 未配置 `OPS_ADMIN_ACCOUNTS`/`OPS_ADMIN_USER+PASSWORD` 或 `OPS_ADMIN_DISABLE=1` 时管理端整体禁用（`/admin` 404）。
6. **POST 自动审计**：管理端所有 POST（排空/停机/业务自定义 POST）进 `AdminAuditLog` 内存环形缓冲，`GET /admin/api/audit?limit=100` 最新在前；启动日志也会打印。
7. **环境变量前缀可换**：默认 `OPS_`，已有项目可设 `OpsKitOptions.EnvPrefix = "APP_"`、`MetricPrefix = "svc_"` 复用原变量/指标名。

## 2. 安装 / 接入

### 引用工程

```xml
<ProjectReference Include="path/to/OpsKit/src/OpsKit.AspNetCore/OpsKit.AspNetCore.csproj" />
```

- 只有 ASP.NET Core 管线需要 `OpsKit.AspNetCore`（net10.0，`FrameworkReference Microsoft.AspNetCore.App`，无第三方 NuGet）。
- 纯 .NET / 控制台 / 游戏服进程只引用 `src/OpsKit.Core/OpsKit.Core.csproj`（netstandard2.1）。
- 若项目不是 net10.0，把 `OpsKit.AspNetCore.csproj` 的 `TargetFramework` 改成你的 ASP.NET Core 主版本即可（代码只用 ASP.NET Core 3.0+ 的基础 API）。

### 最小接入（完整示例见 `samples/MinimalServer/Program.cs`）

```csharp
using OpsKit;
using OpsKit.AspNetCore;

var builder = WebApplication.CreateBuilder(args);
if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")))
    builder.WebHost.UseUrls("http://0.0.0.0:" + (Environment.GetEnvironmentVariable("HTTP_PORT") ?? "3000"));
var app = builder.Build();

// 1) 排空完成后取消等待 → 主流程停 Host
var exit = new CancellationTokenSource();
ServerLifecycle.ConfigureShutdownCallback(() => exit.Cancel());

// 2) 业务排空逻辑（通知在线玩家、刷盘、等/强制结束房间）
ServerLifecycle.RegisterDrainHandler(async (timeout, reason) =>
{
    Console.WriteLine($"drain start reason={reason} timeout={timeout.TotalSeconds}s");
    await Task.Delay(300);
});

// 3) 一行接入：探针/指标/排空接口 + /admin + 自定义管理接口
app.UseOpsKit(new OpsKitOptions { Title = "My Server Admin" }, registry =>
{
    registry.MapGet("time", _ => new { now = DateTime.UtcNow }, "服务器时间");
    registry.MapPost("echo", (_, body) => new { ok = true, echo = body }, "回显（自动审计）");
});

// 4) 业务路由（中间件之后的请求原样交给 next）
app.MapGet("/", () => "hello");

// 5) SIGTERM / SIGINT → BeginDrain → 排空 → exit.Cancel()
using var signals = OpsKitHostExtensions.RegisterOpsKitSignals();

await app.StartAsync();
try { await Task.Delay(Timeout.Infinite, exit.Token); } catch (OperationCanceledException) { }
ServerLifecycle.MarkStopped();
await app.StopAsync();
```

> 如果直接写 `await app.RunAsync()`，需要先把 `app.Lifetime.StopApplication` 接到 shutdown callback：`ServerLifecycle.ConfigureShutdownCallback(() => app.Lifetime.StopApplication());`，这样排空完成后 Host 才会停。

## 3. 接口与会话语义

| 接口 | 方法 | 鉴权 | 说明 |
| --- | --- | --- | --- |
| `/healthCheck` | GET | 无 | liveness；`IsLive`（默认 true，可 `SetLivenessProbe`）；失败 503 |
| `/ready` | GET | 无 | readiness；`Running` 且 readiness 探针通过 200，否则 503 + `{ready,state,reason}` |
| `/version` | GET | 无 | 生命周期快照 JSON（version/instance/state/phase/startedAtUtc/uptimeSeconds/deadlineUnix/deadlineUtc/reason/timeoutSeconds/activeHttpRequests/httpRequestsTotal/drainCount/lastDrainDurationMs/ready/readyReason） |
| `/metrics` | GET | 无 | Prometheus 文本；内置 `{prefix}server_info`、`server_uptime_seconds`、`server_lifecycle_state{state=...}`、`server_ready`、`drain_total`、`drain_last_duration_seconds`、`drain_timeout_seconds`、`drain_deadline_unix`、`http_active_requests`、`http_requests_total`、`process_working_set_bytes`、`process_cpu_percent`、`process_threads`、`process_gc_heap_bytes` + 业务 Gauge |
| `/internal/drain` | POST | 仅回环 | query 或 JSON body：`timeoutSec`、`reason`；返回 `{ok,started,...}` |
| `/internal/shutdown` | POST | 仅回环 | 同上；未传 `timeoutSec` 默认 0 |
| `/admin` | GET | Basic | 内嵌管理单页（发布 / 接口 / 审计） |
| `/admin/api/overview` | GET | Basic | lifecycle/process/server/http/routes 总览 |
| `/admin/api/lifecycle/status` | GET | Basic | 生命周期节点 |
| `/admin/api/lifecycle/drain` | POST | Basic | 开始排空；未传 `timeoutSec` 用 `DefaultTimeout`（`OPS_DRAIN_TIMEOUT_SECONDS` 或 120） |
| `/admin/api/lifecycle/shutdown` | POST | Basic | 立即停机；未传 `timeoutSec` 默认 0 |
| `/admin/api/audit?limit=100` | GET | Basic | `{entries:[...]}` 最新在前 |
| `/admin/api/routes` | GET | Basic | `{routes:[{method,path,description}]}` |
| `/admin/api/{path}` | GET/POST | Basic | 业务注册的扩展接口；POST body 解析为 `JsonNode`（空为 null），非法 JSON 400，异常 500 并记审计 |

管理端 401 响应带 `WWW-Authenticate: Basic realm="...", charset="UTF-8"`；禁用时整个 `/admin` 前缀都返回 404。

## 4. 配置

`OpsKitOptions`（环境变量默认前缀 `OPS_`）：

| 变量 | 默认 | 说明 |
| --- | --- | --- |
| `OPS_MODE`（回退 `MODE`） | `local` | 仅 `prod` 触发生产管理端禁用规则 |
| `OPS_VERSION`（回退 `VERSION`） | 入口程序集版本 | `/version`、指标 `server_info{version}` |
| `OPS_INSTANCE_ID` | `POD_NAME` → `HOSTNAME` → `机器名:进程号` | 实例标识 |
| `OPS_DRAIN_TIMEOUT_SECONDS` | `DefaultDrainTimeoutSeconds`=120 | 1~3600 秒 |
| `OPS_ADMIN_ACCOUNTS` | — | `user:pass,user2:pass2`（`,` `;` 换行分隔） |
| `OPS_ADMIN_USER` / `OPS_ADMIN_PASSWORD` | — | 单账号写法（ACCOUNTS 为空时） |
| `OPS_ADMIN_DISABLE` | `0` | `1` 禁用管理端 |

代码选项：`EnvPrefix`、`DefaultMode`、`Version`、`InstanceId`、`DefaultDrainTimeoutSeconds`、`AdminPath`（`/admin`）、`Title`、`AdminRealm`、`AllowDefaultAdminAccountInNonProd`（true）、`HealthPath`、`ReadyPath`、`VersionPath`、`MetricsPath`、`InternalDrainPath`、`InternalShutdownPath`、`MetricPrefix`（`opskit_`）、`AuditCapacity`（500）。

## 5. 自定义管理接口

```csharp
app.UseOpsKit(null, registry =>
{
    registry.MapGet("players/online", _ => new { count = 12 }, "在线人数");
    registry.MapPost("broadcast", (ctx, body) =>
    {
        var text = body?["text"]?.GetValue<string>() ?? "";
        // ctx.Items[OpsKitMiddleware.AdminUserItemKey] 是当前管理员用户名
        return new { ok = true, text };
    }, "全服广播");
    registry.MapPostAsync("kick", async (ctx, body) => { await Task.Delay(1); return new { ok = true }; }, "踢下线");
});
```

- 返回对象自动 camelCase 序列化；返回字符串时若以 `{` 或 `[` 开头视为已序列化 JSON 原样输出。
- path 不区分大小写、去掉首尾 `/`；GET 用 GET，POST 用 POST（方法不匹配返回 404）。
- POST 默认把原请求体（截断 2000 字符）和结果记审计；可用 query `?target=xxx` 指定审计目标。

## 6. 优雅发布（K8s）

```
K8s 删除旧 Pod
  → 发 SIGTERM + 执行 preStop: POST http://127.0.0.1:${HTTP_PORT}/internal/drain?timeoutSec=${OPS_DRAIN_TIMEOUT_SECONDS}
  → ServerLifecycle.BeginDrain("http-drain" 或 "sigterm")：Phase=Draining
  → readinessProbe /ready 返回 503 → 立即摘流
  → RegisterDrainHandler(timeout, reason)：通知在线玩家 / 刷盘 / 等待或强制结束房间（上限 timeout + 10s）
  → RegisterGracefulStopHandler：等在途 HTTP 归零（UseOpsKit 自动注册，最多 5s）
  → RegisterStoppingHandler
  → ConfigureShutdownCallback：Host 停止；进程退出前 MarkStopped()
terminationGracePeriodSeconds (180) > OPS_DRAIN_TIMEOUT_SECONDS (120) + 收尾时间
```

- **滚动发布**：`deploy/k8s/deployment.yaml` + `deploy/scripts/rolling-release.sh <image:tag>`（迁移 Job 可选 `SKIP_MIGRATION=0`；失败 `AUTO_ROLLBACK=1` 自动回滚镜像；容器内冒烟 `/ready` `/healthCheck` `/version` 含 `"state":"Running"`）。
- **蓝绿发布**：`deploy/k8s/bluegreen/`（`${APP_NAME}-blue/green` + Service 按 `color` 切流）+ `deploy/scripts/bluegreen-release.sh <image:tag>` / `--rollback`；目标颜色先冒烟再切流，失败不切流并缩容目标颜色。
- **灰度发布**：`deploy/k8s/canary/`（`${APP_NAME}-stable/canary`，Service 只选 `app` 按副本比例切流）+ `deploy/scripts/canary-release.sh <image:tag>`（`CANARY_STEPS=25,50,75` 逐步放大、每步冒烟、`CANARY_PAUSE_SECONDS` 观察、`AUTO_PROMOTE=1` 转正）/ `--promote` / `--rollback`。
- **本地冒烟**：`bash deploy/scripts/local-smoke.sh`（publish → 启动 → 查探针/指标 → `/internal/drain` → 等退出）。
- **运维命令行**：`HTTP_BASE=http://127.0.0.1:3000 bash deploy/scripts/admin-ops.sh health|version|status|overview|metrics|routes|audit 20|drain 120 "原因"|shutdown 0|call POST echo '{"a":1}'`。
- 模板默认应用名 `my-server`、端口 `3000`，全部替换成你的应用名/镜像/环境变量后使用；详见 `references/k8s.md` 与 `deploy/README.md`。

## 7. 业务指标

```csharp
OpsMetrics.RegisterGauge("lobby_sessions", "在线玩家数", () => lobby.OnlineCount);
OpsMetrics.RegisterGauge("rooms_active", "活跃房间数", () => RoomCountOrNull()); // 返回 null 输出 NaN
```

- 名字不带前缀：`lobby_sessions` → `opskit_lobby_sessions`；同名覆盖；`UnregisterGauge(name)` 移除；回调抛异常输出 `NaN`。
- HTTP 在途/总请求由 `UseOpsKit` 中间件自动统计；如果不走中间件也可手动 `OpsMetrics.BeginHttpRequest()` / `EndHttpRequest()`。

## 8. 常见坑

| 现象 | 原因 / 处理 |
| --- | --- |
| 调 `/internal/drain` 返回 403 | 只允许回环地址（`127.0.0.1`/`::1`）；K8s preStop 在容器内用 `127.0.0.1` 调，外部调用请走 `/admin/api/lifecycle/drain` |
| 生产 `/admin` 404 | `OPS_MODE=prod` 且没配 `OPS_ADMIN_ACCOUNTS`（或 `OPS_ADMIN_USER+PASSWORD`），或 `OPS_ADMIN_DISABLE=1` |
| 生产 `/admin` 一直 401 | 没配 `OPS_ADMIN_ACCOUNTS` 时非生产会回落 `admin/admin123`，生产是禁用（404）不是 401；401 检查账号密码与 `user:pass` 格式 |
| 收到 SIGTERM 后进程没退出 | 没调 `ServerLifecycle.ConfigureShutdownCallback` 取消主循环/停 Host，或主流程不是等待该 token |
| 排空超时仍卡住 | drain handler 超过 `timeout + 10s` 会打警告继续退出；检查 handler 内部是否忽略传入 timeout |
| `/ready` 一直 503 | `Phase != Running`，或 `SetReadinessProbe` 返回 false / 抛异常；看 `/ready` 的 `reason` |
| 指标名不对 | 前缀默认 `opskit_`；改 `MetricPrefix` 或看 `/metrics` 实际文本；旧项目可设 `EnvPrefix="APP_"` + `MetricPrefix="svc_"` 复用原变量/指标名 |
| 自定义管理接口 404 | 路径必须挂在 `/admin/api/{path}`，方法（GET/POST）要匹配；path 不支持路由参数 |
| 中间件放在 `UseRouting` 之后请求不进 OpsKit | `UseOpsKit` 必须放在管线前部（`UseRouting/UseEndpoints` 之前） |

更多排错见 `references/troubleshooting.md`。

## 9. 参考文档（按需读取）

- `references/api.md`：Core / AspNetCore 全部公开 API 签名与行为。
- `references/integration.md`：ASP.NET Core 最小 API、WebApplication `RunAsync`、已有 Web 场景管线、纯控制台（Core-only）接入步骤；环境变量/账号/探针/自定义接口完整示例。
- `references/k8s.md`：Dockerfile 模板、K8s 滚动/蓝绿/灰度清单、Prometheus 抓取/告警、CI、脚本与参数速查。
- `references/recipes.md`：常见配方（游戏服 drain 收尾、等待房间、数据库 readiness、业务 Gauge、自定义管理接口、多环境账号、独立管理端口、兼容旧前缀）。
- `references/troubleshooting.md`：按症状排查表。
