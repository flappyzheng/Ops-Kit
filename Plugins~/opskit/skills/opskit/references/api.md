# OpsKit API 参考

命名空间：`OpsKit`（Core）与 `OpsKit.AspNetCore`（AspNetCore）。

## OpsKit.Core

### `OpsKitOptions`

| 成员 | 默认 | 说明 |
| --- | --- | --- |
| `EnvPrefix` | `"OPS_"` | 环境变量前缀；`ReadEnv("X")` 读 `{EnvPrefix}X` |
| `DefaultMode` | `"local"` | `ResolveMode()`：`{prefix}MODE` → `MODE` → `DefaultMode` |
| `Version` | `null` | `ResolveVersion()`：`Version` → `{prefix}VERSION` → `VERSION` → 入口程序集版本 → `"unknown"` |
| `InstanceId` | `null` | 启动时解析：`InstanceId` → `{prefix}INSTANCE_ID` → `POD_NAME` → `HOSTNAME` → `机器名:进程号` |
| `DefaultDrainTimeoutSeconds` | `120` | 可被 `{prefix}DRAIN_TIMEOUT_SECONDS` 覆盖 |
| `AdminPath` | `"/admin"` | 管理端根路径 |
| `Title` | `"OpsKit Admin"` | 页面标题 |
| `AdminRealm` | `"OpsKit Admin"` | Basic Auth realm |
| `AllowDefaultAdminAccountInNonProd` | `true` | 非生产未配置账号时回落 `admin/admin123` |
| `HealthPath` / `ReadyPath` / `VersionPath` / `MetricsPath` | `/healthCheck` `/ready` `/version` `/metrics` | 探针与指标路径 |
| `InternalDrainPath` / `InternalShutdownPath` | `/internal/drain` `/internal/shutdown` | 仅回环的 preStop 接口 |
| `MetricPrefix` | `"opskit_"` | Prometheus 指标前缀 |
| `AuditCapacity` | `500` | 审计内存条数 |

### `ServerLifecycle`（静态）

- 状态：`Phase`（`ServerLifecyclePhase { Running, Draining, Stopping, Stopped }`）、`IsRunning`、`IsDraining`、`IsShuttingDown`、`DrainCount`、`LastDrainDurationMs`（-1 表示未排空过）、`DeadlineUnix`、`DeadlineUtc`、`Timeout`、`Reason`、`StartedAtUtc`、`UptimeSeconds`、`Version`、`InstanceId`、`Options`、`CurrentDrainTask`。
- 探针：`IsReady`、`IsLive`、`ReadinessFailureReason`（`lifecycle=<Phase>` / `readiness probe failed` / `readiness probe threw: ...`）。
- 配置：`Configure(OpsKitOptions)`（启动最早阶段调用一次，解析实例/版本/默认超时）、`ConfigureShutdownCallback(Action?)`、`SetLivenessProbe(Func<bool>?)`、`SetReadinessProbe(Func<bool>?)`。
- 回调：`RegisterDrainHandler(Func<TimeSpan, string, Task>?)`（覆盖式，只能有一个）、`RegisterGracefulStopHandler(Func<Task>)`、`RegisterStoppingHandler(Func<Task>)`（追加式，按注册顺序）、`ClearGracefulStopHandlers()`。
- 排空：`BeginDrain(string reason = "manual", TimeSpan? timeout = null) : bool`（首次 true，重复 false；timeout 夹在 0~1h；默认 `DefaultTimeout`）、`WaitForDrainAsync()`、`MarkStopped()`、`ResetForTests()`。
- 工具：`DefaultTimeout`、`ParseTimeoutSeconds(string? text, int fallback = 120)`（负数→0，>3600→3600，无法解析→fallback）、`ResolveInstanceId(configured, prefixedInstanceId, podName, hostname, machineName, processId)`。
- 注意：`Configure` 会重置 `StartedAtUtc` 与当前 `Timeout`（不改变 Phase）。drain handler 保护时间 = `timeout + 10s`；handler 抛异常/超时只记日志，仍继续 graceful stop → stopping → shutdown。

### `AdminAuth`

- 属性：`Disabled`、`IsProd`、`Mode`、`UsesDefaultAccount`、`Users`（排序后的账号名）、`Realm`。常量 `DefaultUser = "admin"`、`DefaultPassword = "admin123"`。
- `AdminAuth.FromEnvironment(OpsKitOptions) : AdminAuth`：
  1. `{prefix}ADMIN_ACCOUNTS`（`user:pass,user2:pass2`，也支持 `;`/换行；空/非法条目跳过）；
  2. 否则 `{prefix}ADMIN_USER` + `{prefix}ADMIN_PASSWORD`；
  3. 否则：`{prefix}ADMIN_DISABLE=1` → 禁用；`mode == "prod"` → 禁用；非生产且 `AllowDefaultAdminAccountInNonProd` → `admin/admin123`（`UsesDefaultAccount=true`）；否则禁用。
- `ParseAccounts(string?) : Dictionary<string,string>`。
- `Authenticate(string? authorizationHeader, out string user) : AdminAuthResult { Ok, Missing, Invalid }`：校验 `Basic base64(user:pass)`，密码用 SHA256 哈希 + `CryptographicOperations.FixedTimeEquals` 比较。
- `Describe() : string`：`disabled` / `default(admin/admin123)` / 逗号分隔用户名。

### `AdminAuditLog`（静态）

- `Configure(int capacity)`（最小 1，超出裁剪）、`Capacity`。
- `Add(string? user, string? ip, string? action, string? target, string? args, bool ok, string? message)`：时间 ISO UTC；`args` 截断 2000、`message` 截断 1000；写 `OpsLog.WriteInfo("[Admin] audit ...")`。
- `Snapshot(int limit) : List<AdminAuditEntry>`：最新在前，`limit` 夹在 1..capacity。
- `ClearForTests()`。
- `AdminAuditEntry`：`Time`、`User`、`Ip`、`Action`、`Target`、`Args`、`Ok`、`Message`。

### `OpsMetrics`（静态）

- `HttpActiveRequests`、`HttpRequestsTotal`、`BeginHttpRequest()`、`EndHttpRequest()`、`ResetForTests()`。
- `RegisterGauge(string name, string help, Func<double?> value)`（name 不含前缀；返回 null/抛异常→`NaN`）、`UnregisterGauge(string name) : bool`。
- `RenderPrometheus() : string`：每次渲染追加 `# HELP` + `# TYPE <name> gauge` + `<name>[{labels}] <value>`；自定义 gauge 按名字排序；前缀取 `ServerLifecycle.Options.MetricPrefix`；内置指标见 SKILL.md 第 3 节。

### `ProcessMetrics`

- `Snapshot() : ProcessMetricsSnapshot { Pid, UptimeSeconds, CpuPercent, WorkingSetMb, PrivateMemoryMb, GcHeapMb, ThreadCount, ProcessorCount }`；CPU% 用两次采样间进程 CPU 时间 / 墙钟 / 核数，首次 0。

### `OpsLog`（静态）

- `Action<string>? Info / Warning / Error`（默认 Console；`UseOpsKit`/测试可改写）；`WriteInfo/WriteWarning/WriteError` 吞掉 logger 异常。

## OpsKit.AspNetCore

### `OpsKitHostExtensions`（静态，`using OpsKit.AspNetCore`）

- `app.UseOpsKit(OpsKitOptions? options = null, Action<OpsKitAdminRegistry>? configureRegistry = null) : OpsKitAdminRegistry`
  - `options != null` 时调用 `ServerLifecycle.Configure(options)`；否则复用已有 `ServerLifecycle.Options`（未配置则默认 `OPS_`）。
  - 配置 `AdminAuditLog`、`AdminAuth.FromEnvironment`，打印启用/禁用/默认账号日志。
  - 首次调用时注册 graceful stop handler：`WaitForActiveRequestsAsync(5s)`（重复 `UseOpsKit` 不重复注册）。
  - `app.UseMiddleware<OpsKitMiddleware>(options, auth, registry)`。
- `WaitForActiveRequestsAsync(TimeSpan timeout)`：轮询 `OpsMetrics.HttpActiveRequests == 0`，20ms 间隔。
- `RegisterOpsKitSignals(string sigtermReason = "sigterm", string sigintReason = "sigint") : IDisposable`：`PosixSignalRegistration.Create(SIGTERM/SIGINT)`，`context.Cancel = true; ServerLifecycle.BeginDrain(reason)`；Dispose 注销。需要 .NET 6+。

### `OpsKitAdminRegistry`

- `Routes : IReadOnlyList<RouteInfo>`（`RouteInfo { Method, Path, Description }`，按 path+method 排序）。
- `MapGet(string path, Func<HttpContext, object?> handler, string description = "")`
- `MapGetAsync(string path, Func<HttpContext, Task<object?>> handler, string description = "")`
- `MapPost(string path, Func<HttpContext, JsonNode?, object?> handler, string description = "")`
- `MapPostAsync(string path, Func<HttpContext, JsonNode?, Task<object?>> handler, string description = "")`
- path 归一化：trim 后去首尾 `/`；大小写不敏感；返回对象自动 `OpsJson.Serialize`（camelCase + 中文不转义）；返回字符串若以 `{`/`[` 开头原样输出，否则按 JSON 字符串输出。

### `OpsJson`

- `Options`（camelCase、大小写不敏感、`UnsafeRelaxedJsonEscaping`）、`NodeOptions`、`Serialize(object?)`、`Parse(string?)`（非法 JSON 返回 null）、`NodeToString(JsonNode?)`。

### `OpsKitMiddleware`

- 常量 `AdminUserItemKey = "OpsAdminUser"`（鉴权通过后 `HttpContext.Items[AdminUserItemKey]` = 用户名）。
- `InvokeAsync` 对整个请求包裹 `OpsMetrics.BeginHttpRequest/EndHttpRequest`（包括 OpsKit 自身接口）。
- 路由顺序：`path` 在 `AdminPath` 下 → 管理端；否则运维接口（`/healthCheck` `/ready` `/version` `/metrics` `/internal/drain` `/internal/shutdown`）；否则 `_next`。
- 返回 key 说明：`/internal/*` 与 `/admin/api/lifecycle/*` 返回生命周期节点 + `ok` + `started`；`/admin/api/lifecycle/*` 与自定义 POST 记审计；`X-Forwarded-For` 首段作为审计 IP。

### 管理端页面

`OpsKitAdminPage.Render(options, registry, adminPath)` 内嵌 HTML（无外部资源）：顶部标题/mode/state 徽标/自动刷新(3s)/刷新；卡片：生命周期、版本、运行时长、在途 HTTP、CPU、进程内存；页签：**发布**（生命周期详情 + 超时/原因输入 + 开始排空/立即优雅停机）、**接口**（`/admin/api/routes` 列表 + 一键调用）、**审计**（`/admin/api/audit?limit=100`）。所有请求相对 `BASE = AdminPath`（如 `/admin`）。
