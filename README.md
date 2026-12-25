# OpsKit

给任意 .NET 服务即插即用的**管理端 + 优雅发布（生命周期排空）+ 健康探针 + Prometheus 指标 + K8s 发布模板/脚本**工具包。

一个仓库、内部按职责分模块，按需引用：

| 模块 | 目标框架 | 说明 |
| --- | --- | --- |
| `src/OpsKit.Core` | netstandard2.1（零依赖） | 生命周期状态机 `ServerLifecycle`、管理端鉴权 `AdminAuth`、审计 `AdminAuditLog`、指标 `OpsMetrics`、进程指标 `ProcessMetrics`、配置 `OpsKitOptions` |
| `src/OpsKit.AspNetCore` | net10.0（`FrameworkReference Microsoft.AspNetCore.App`） | 一行 `app.UseOpsKit()` 接入全部 HTTP 接口与管理端页面、`RegisterOpsKitSignals()` 接管 SIGTERM/SIGINT、自定义管理接口注册表、内嵌管理面板 |
| `src/OpsKit.Fantasy` | net10.0（引用 `Fantasy-Next.Server`） | Fantasy-Next 接入适配：`OpsKitHttpLifecycle`（HttpLifecycle 基类，自动 `UseOpsKit` + `RegisterAdmin` 回调）、`OpsKitFantasyLog`（OpsLog → Fantasy.Log 桥接）、`SceneThread`（后台线程投递回 Fantasy Scene 线程） |
| `deploy/` | — | Dockerfile 模板、K8s 滚动/蓝绿清单、Prometheus 抓取与告警规则、CI 示例、运维/发布/冒烟脚本 |
| `Plugins~/opskit` | — | 给 AI Agent（Claude Code / Codex 等）安装使用的 skill |
| `samples/MinimalServer` | net10.0 | 最小可运行示例（`dotnet run` 即可看到管理端与探针） |
| `tests/OpsKit.Verify` | net10.0 | 自测（纯单测 + 真实 Kestrel HTTP 集成测试，无外部依赖） |

## 特性

- **优雅发布闭环**：`SIGTERM/SIGINT`、K8s `preStop` 的 `/internal/drain`、管理端「开始排空 / 立即停机」三条入口统一走 `ServerLifecycle.BeginDrain`：
  `Running → Draining（/ready 变 503 摘流，执行业务 drain handler）→ 收尾 handler（等在途 HTTP 归零）→ Stopping → 触发 Host 关闭 → Stopped`。
- **健康与版本**：`/healthCheck`（liveness，可挂探针）、`/ready`（readiness，Draining 自动 503，可挂依赖探针）、`/version`（版本/实例/阶段/截止时间/在途请求/排空次数）。
- **Prometheus 指标**：`/metrics` 输出 `opskit_server_info`、`opskit_server_lifecycle_state`、`opskit_server_ready`、`opskit_drain_*`、`opskit_http_*`、`opskit_process_*`，支持 `OpsMetrics.RegisterGauge` 注册业务 Gauge，前缀可改。
- **管理端 `/admin`**：内嵌单页（无外部静态资源），Basic Auth；总览 + 「发布」排空/停机 + 「接口」调用业务注册的自定义管理 API + 「审计」记录；所有 POST 自动记审计。
- **零侵入中间件**：不依赖 Endpoint Routing / MVC，WebApplication、第三方框架 Web 管线、自定义 `app.Use(...)` 管线都能用。
- **部署套件**：滚动、蓝绿、灰度三套 K8s 模板、`rolling-release.sh`、`bluegreen-release.sh`（自动回滚）、`admin-ops.sh`、`local-smoke.sh`、`release.sh`、Prometheus 规则、CI 示例。

## 快速开始

### 1. 引用工程

`OpsKit.AspNetCore` 已引用 `OpsKit.Core`，一般只需引用 AspNetCore：

```xml
<ProjectReference Include="path/to/OpsKit/src/OpsKit.AspNetCore/OpsKit.AspNetCore.csproj" />
```

（非 ASP.NET 场景，如纯控制台 / 后台工作进程，只引用 `OpsKit.Core` 即可使用生命周期状态机与指标。）

### 2. 接入（最小示例，见 `samples/MinimalServer/Program.cs`）

```csharp
using OpsKit;
using OpsKit.AspNetCore;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

// 排空完成后让主流程退出
var exit = new CancellationTokenSource();
ServerLifecycle.ConfigureShutdownCallback(() => exit.Cancel());

// 业务排空逻辑：通知在线玩家、刷盘、等待/强制结束房间都放这里
ServerLifecycle.RegisterDrainHandler(async (timeout, reason) =>
{
    Console.WriteLine($"drain start reason={reason} timeout={timeout.TotalSeconds}s");
    await Task.Delay(300);
});

// 一行接入：探针/指标/排空接口 + /admin（可注册自定义管理接口）
app.UseOpsKit(new OpsKitOptions { Title = "My Server Admin" }, registry =>
{
    registry.MapGet("time", _ => new { now = DateTime.UtcNow }, "服务器时间");
    registry.MapPost("echo", (_, body) => new { ok = true, echo = body }, "回显（自动审计）");
});

app.MapGet("/", () => "hello");

// SIGTERM / SIGINT → BeginDrain → 排空 → 退出
using var signals = OpsKitHostExtensions.RegisterOpsKitSignals();

await app.StartAsync();
try { await Task.Delay(Timeout.Infinite, exit.Token); } catch (OperationCanceledException) { }
ServerLifecycle.MarkStopped();
await app.StopAsync();
```

### 3. 本地跑起来

```bash
dotnet run --project samples/MinimalServer
# 或
bash deploy/scripts/local-smoke.sh
```

- 管理端：<http://127.0.0.1:3000/admin>（非生产默认 `admin / admin123`，生产必须配置 `OPS_ADMIN_ACCOUNTS`）
- 运维接口：`/healthCheck`、`/ready`、`/version`、`/metrics`；本机回环可调 `POST /internal/drain?timeoutSec=30`、`POST /internal/shutdown`
- 命令行：`HTTP_BASE=http://127.0.0.1:3000 bash deploy/scripts/admin-ops.sh health`、`status`、`overview`、`metrics`、`drain 30 "发布"`、`routes`、`call POST echo '{"a":1}'`、`audit 20`

## 配置（环境变量，前缀默认 `OPS_`，可改为 `APP_`、`SVC_` 等复用已有变量）

| 变量 | 默认 | 说明 |
| --- | --- | --- |
| `OPS_MODE`（回退 `MODE`） | `local` | 运行模式；`prod` 且未配置管理端账号时自动禁用管理端 |
| `OPS_VERSION`（回退 `VERSION`） | 入口程序集版本 | 服务版本，显示在 `/version`、`/metrics` 的 `server_info{version=...}` |
| `OPS_INSTANCE_ID` | `POD_NAME` → `HOSTNAME` → `机器名:进程号` | 实例标识 |
| `OPS_DRAIN_TIMEOUT_SECONDS` | 120（1~3600） | 默认排空超时；必须小于 K8s `terminationGracePeriodSeconds` |
| `OPS_ADMIN_ACCOUNTS` | — | 管理端账号 `user:pass,user2:pass2`（也支持 `;`/换行分隔） |
| `OPS_ADMIN_USER` / `OPS_ADMIN_PASSWORD` | — | 单账号写法（`OPS_ADMIN_ACCOUNTS` 为空时生效） |
| `OPS_ADMIN_DISABLE` | `0` | `1` 完全禁用管理端（`/admin` 返回 404） |
| `OPS_AUDIT_CAPACITY` | 500 | （代码选项 `OpsKitOptions.AuditCapacity`）审计内存保留条数 |

其它选项通过 `OpsKitOptions` 配置：`EnvPrefix`、`AdminPath`（默认 `/admin`）、`Title`、`AdminRealm`、`AllowDefaultAdminAccountInNonProd`、`HealthPath`、`ReadyPath`、`VersionPath`、`MetricsPath`、`InternalDrainPath`、`InternalShutdownPath`、`MetricPrefix`（默认 `opskit_`）、`DefaultDrainTimeoutSeconds`。

安全约定：非生产环境未配置账号时回落到 `admin/admin123`（启动日志会告警）；生产环境（`mode=prod`）未配置账号或 `OPS_ADMIN_DISABLE=1` 时管理端禁用。

## HTTP 接口

| 接口 | 方法 | 鉴权 | 说明 |
| --- | --- | --- | --- |
| `/healthCheck` | GET | 无 | liveness；返回 `{"status":"ok"}`，liveness 探针失败 503 |
| `/ready` | GET | 无 | readiness；`Running` 且 readiness 探针通过返回 200，否则 503 + 原因 |
| `/version` | GET | 无 | 生命周期快照（version/instance/state/uptime/deadline/reason/timeout/activeHttpRequests/drainCount/lastDrainDurationMs/ready） |
| `/metrics` | GET | 无 | Prometheus 文本格式指标 |
| `/internal/drain` | POST | 仅回环 | 触发排空；query/body：`timeoutSec`、`reason`；供 K8s preStop 调用 |
| `/internal/shutdown` | POST | 仅回环 | 触发排空，未传 `timeoutSec` 默认 0（立即收尾） |
| `/admin` | GET | Basic | 管理端单页 |
| `/admin/api/overview` | GET | Basic | 生命周期 + 进程 + 服务 + HTTP + 路由总览 |
| `/admin/api/lifecycle/status` | GET | Basic | 生命周期状态节点 |
| `/admin/api/lifecycle/drain` | POST | Basic | 开始排空（缺省用 `OPS_DRAIN_TIMEOUT_SECONDS`） |
| `/admin/api/lifecycle/shutdown` | POST | Basic | 立即停机（未传 `timeoutSec` 默认 0） |
| `/admin/api/audit?limit=100` | GET | Basic | 最近审计（最新在前） |
| `/admin/api/routes` | GET | Basic | 已注册的自定义管理接口 |
| `/admin/api/{path}` | GET/POST | Basic | 业务通过 `OpsKitAdminRegistry` 注册；POST 自动审计，非法 JSON 400，异常 500 |

## 生命周期回调（执行顺序）

1. `ServerLifecycle.RegisterDrainHandler((timeout, reason) => Task)`：进入 Draining 时执行（业务收尾：通知玩家、刷盘、等待房间）。保护时间 = `timeout + 10s`，超时或异常仍继续退出。
2. `ServerLifecycle.RegisterGracefulStopHandler(() => Task)`：停监听、等在途 HTTP 归零（`UseOpsKit` 已自动注册等待最多 5s）。
3. `ServerLifecycle.RegisterStoppingHandler(() => Task)`：进入 Stopping 前执行。
4. `ServerLifecycle.ConfigureShutdownCallback(Action)`：取消 Host，进程退出；宿主退出前调用 `ServerLifecycle.MarkStopped()`。
5. 可选 `ServerLifecycle.SetReadinessProbe(Func<bool>)` / `SetLivenessProbe(Func<bool>)`（数据库/下游依赖检查）。

## 优雅发布（K8s）

> 依赖：滚动更新会先添加新 Pod（`/ready` 200 才接流量），再删除旧 Pod：旧 Pod 收到 SIGTERM 并执行 preStop → `POST /internal/drain` → `/ready` 503 摘流 → 业务排空 → 退出。
> `terminationGracePeriodSeconds`（模板 180）必须大于 `OPS_DRAIN_TIMEOUT_SECONDS`（模板 120）+ 收尾时间。

模板见 `deploy/`，详细步骤见 [`deploy/README.md`](deploy/README.md)：

- `deploy/docker/Dockerfile.template`：.NET 10 多阶段构建模板（`APP_PROJECT`/`APP_DLL`/`GIT_SHA` 构建参数）。
- `deploy/k8s/`：滚动发布（Deployment + Service + ConfigMap + Secret 示例 + PDB + 迁移 Job + kustomization）。
- `deploy/k8s/bluegreen/`：蓝绿发布（blue/green 两套 Deployment + 按 `color` 切流的 Service）。
- `deploy/k8s/canary/`：灰度发布（stable/canary 两套 Deployment，Service 同时选中，按副本比例切流）。
- `deploy/scripts/rolling-release.sh`：迁移（可选）→ 更新镜像 → 等 rollout → 容器内冒烟 `/ready` `/healthCheck` `/version`，失败自动回滚镜像。
- `deploy/scripts/bluegreen-release.sh`：部署非活跃颜色 → 冒烟 → 切 Service → 缩容旧颜色（走 preStop 排空）；`--rollback` 切回。
- `deploy/scripts/canary-release.sh`：按 `CANARY_STEPS` 逐步放大 canary 副本比例 → 每步冒烟 → 转正或 `--rollback` 缩容 canary。
- `deploy/scripts/admin-ops.sh`：运维命令行（健康/状态/指标/排空/停机/调用自定义接口/审计）。
- `deploy/scripts/local-smoke.sh`：本地 publish + 启动 + 校验 + drain 优雅退出的冒烟脚本。
- `deploy/scripts/release.sh`：一条命令（校验 → 构建推送 → 滚动/蓝绿/灰度，`RELEASE_MODE=rolling|bluegreen|canary`）。
- `deploy/monitoring/`：Prometheus 抓取与告警规则示例。
- `deploy/ci/gitlab-ci.example.yml`：CI 示例。

## Fantasy-Next 接入（`OpsKit.Fantasy`）

```csharp
// 启动前：桥接日志 + Configure 进程级配置
using OpsKit.Fantasy;
OpsKitFantasyLog.BridgeToFantasyLog();
ServerLifecycle.Configure(options);

// Web 场景 Lifecycle：继承 OpsKitHttpLifecycle，只写业务管理接口
[Collectible("Web")]
public sealed class MyHttpLifecycle : OpsKitHttpLifecycle
{
    protected override OpsKitOptions? CreateOptions() => null; // 复用已 Configure 的配置
    protected override void RegisterAdmin(OpsKitAdminRegistry registry, Scene webScene)
        => registry.MapGet("/api/players", ...);
}

// 后台线程（如 drain handler）要访问 Scene：用 SceneThread 投递回场景线程
await SceneThread.RunAsync(scene, () => DrainOnSceneAsync(...), e => Log.Error(e));
```

## 自测

```bash
dotnet run --project tests/OpsKit.Verify -c Release
```

覆盖：超时/实例解析、环境变量解析、排空状态机与回调顺序、探针、异常容错、管理端鉴权（默认账号/生产禁用/多账号/显式禁用）、审计环形缓冲、Prometheus 文本、真实 Kestrel 下的全部 HTTP 接口与自定义管理接口路径。

## 开发

```bash
dotnet build src/OpsKit.AspNetCore/OpsKit.AspNetCore.csproj -c Release
dotnet build src/OpsKit.Fantasy/OpsKit.Fantasy.csproj -c Release
dotnet run --project tests/OpsKit.Verify -c Release
bash deploy/scripts/local-smoke.sh
```

要求 .NET 10 SDK（`OpsKit.Core` 为 netstandard2.1，无第三方 NuGet 依赖）。

## License

MIT
