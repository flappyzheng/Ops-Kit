# OpsKit 常见配方

## 1. 游戏服排空：通知在线玩家 + 等待房间结束（带超时）

```csharp
ServerLifecycle.RegisterDrainHandler(async (timeout, reason) =>
{
    // 1) 通知所有在线会话（发公告/掉线倒计时）
    await gate.BroadcastAsync($"服务器维护（{reason}），{timeout.TotalSeconds:0} 秒后断开");

    // 2) 停止接受新房间/新登录
    lobby.StopAccepting();

    // 3) 等待已有房间结束，但不超过 timeout（留 2 秒缓冲给收尾）
    var waitBudget = TimeSpan.FromSeconds(Math.Max(0, timeout.TotalSeconds - 2));
    using var cts = new CancellationTokenSource(waitBudget);
    try
    {
        await rooms.WaitAllFinishedAsync(cts.Token);
    }
    catch (OperationCanceledException)
    {
        // 超时：强制结束剩余房间并刷盘
    }

    await rooms.ForceCloseAllAsync();
    await players.FlushAllAsync();
});
```

- 框架会在 `timeout + 10s` 后强制继续流程（打警告），但不要依赖它，handler 内部自己尊重 `timeout`。
- 想立即停机（不走等待）：管理端「立即优雅停机」或 `POST /admin/api/lifecycle/shutdown`（默认 timeoutSec=0）。

## 2. 依赖就绪探针（数据库/下游/启动预热）+ 本地结果缓存

```csharp
static bool _dbOk;
var gate = new SemaphoreSlim(1, 1);
var lastCheck = DateTime.MinValue;

ServerLifecycle.SetReadinessProbe(() =>
{
    // 快速路径：1 秒内复用上次结果，避免每个 /ready 都打数据库
    if ((DateTime.UtcNow - lastCheck).TotalSeconds < 1) return _dbOk;
    if (!gate.Wait(0)) return _dbOk;
    try
    {
        _dbOk = db.Ping(TimeSpan.FromMilliseconds(300));
        lastCheck = DateTime.UtcNow;
        return _dbOk;
    }
    finally { gate.Release(); }
});
```

- liveness 不要挂外部依赖（避免 DB 抖动导致 Pod 被反复重启），保持默认或只检查进程内部死锁。
- `/ready` 返回 `{ready, state, reason}`；`reason` 会是 `lifecycle=Draining` / `readiness probe failed` / `readiness probe threw: ...`。

## 3. 自定义管理接口 + 审计

```csharp
app.UseOpsKit(null, registry =>
{
    registry.MapGet("stats", _ => new {
        online = players.OnlineCount,
        rooms = rooms.Count,
        uptime = ServerLifecycle.UptimeSeconds,
    }, "在线与房间统计");

    registry.MapPost("kick", (ctx, body) =>
    {
        var openId = body?["openId"]?.GetValue<string>() ?? throw new ArgumentException("openId 必填");
        var reason = body?["reason"]?.GetValue<string>() ?? "管理员踢下线";
        var ok = sessions.Kick(openId, reason);
        return new { ok, openId };
    }, "踢下线（参数 openId, reason）");

    registry.MapPostAsync("announce", async (ctx, body) =>
    {
        var text = body?["text"]?.GetValue<string>() ?? "";
        await gate.BroadcastAsync(text);
        return new { ok = true, text };
    }, "全服公告（参数 text）");

    registry.MapGet("online", _ => JsonSerializer.Serialize(players.Snapshot(), OpsJson.Options), "在线列表");
});
```

- 调用：`curl -u admin:admin123 -H 'Content-Type: application/json' -d '{"openId":"123"}' http://127.0.0.1:3000/admin/api/kick?target=123`
- 管理端页面「接口」页签会列出这些接口并可直接点调。
- 审计里能看到 `user/ip/action/target/args/ok/message`；`action` 是 path（如 `kick`），`target` 来自 `?target=`，`args` 是原始请求体。

## 4. 业务 Prometheus Gauge

```csharp
OpsMetrics.RegisterGauge("players_online", "在线玩家数", () => players.OnlineCount);
OpsMetrics.RegisterGauge("rooms_active", "活跃房间数", () => rooms.Count);
OpsMetrics.RegisterGauge("rooms_waiting", "等待中房间数", () => rooms.WaitingCount);
OpsMetrics.RegisterGauge("db_ok", "数据库可用(1/0)", () => db.LastOk ? 1 : 0);

// 从另一个场景/线程取数且允许超时：
OpsMetrics.RegisterGauge("lobby_sessions", "大厅在线会话数", () =>
    sceneBridge.TryRead(() => lobby.SessionCount, TimeSpan.FromMilliseconds(300))); // 失败返回 null → NaN
```

对应告警示例：

```yaml
- alert: HighOnlineSpike
  expr: opskit_players_online > 5000
  for: 2m
```

## 5. 兼容旧环境变量与指标前缀

已有项目（如 RollsRoyce）沿用 `RR_` 前缀：

```csharp
var options = new OpsKitOptions
{
    EnvPrefix = "RR_",         // 读 RR_MODE / RR_DRAIN_TIMEOUT_SECONDS / RR_ADMIN_ACCOUNTS / RR_ADMIN_USER / RR_ADMIN_PASSWORD / RR_ADMIN_DISABLE / RR_INSTANCE_ID / RR_VERSION
    MetricPrefix = "rr_",      // 指标输出 rr_server_info / rr_server_ready / rr_drain_* ...
    Title = "RollsRoyce Admin",
    AdminRealm = "RollsRoyce Admin",
};
app.UseOpsKit(options, registry => { /* 业务接口 */ });
```

- 若旧变量叫 `RR_SERVER_VERSION` 而 `ResolveVersion` 读 `RR_VERSION`：在启动前 `Environment.SetEnvironmentVariable("RR_VERSION", Environment.GetEnvironmentVariable("RR_SERVER_VERSION"))`，或 `options.Version = 你的版本`。
- 若旧管理端在独立端口（如 28080），可在该端口 Host 上 `UseOpsKit`，业务主端口只需探针时可用第二个 Host 或只在管理端 Host 上挂全部（`/healthCheck` 等也可在该端口）。

## 6. 独立管理端口 / 仅暴露探针

场景 A：业务和管理同端口（默认，推荐）。

场景 B：业务端口只暴露 `/healthCheck /ready /version /metrics`，管理端放在内网端口：

```csharp
// 内网管理 Host
adminApp.UseOpsKit(options, registry => { ... });
// 业务 Host：同一个 options 手工注册一个 OpsKitMiddleware，但把 AdminPath 指到内网或用一个只含探针的子选项
```

更简单：`OpsKitOptions.AdminPath = "/internal-ops"` 并让 Ingress 只放行 `:3000` 的探针路径、内网 LB 放行 `/internal-ops`。

## 7. 排空时等待在途 HTTP 请求（自定义管线）

`UseOpsKit` 已自动注册 `WaitForActiveRequestsAsync(5s)`。如果不用 `UseOpsKit` 而直接构造 `OpsKitMiddleware`，请自行注册：

```csharp
ServerLifecycle.RegisterGracefulStopHandler(() => OpsKitHostExtensions.WaitForActiveRequestsAsync(TimeSpan.FromSeconds(5)));
```

## 8. 单元测试里重置静态状态

```csharp
[Fact]
public async Task Drain_Should_Notify_Host()
{
    ServerLifecycle.ResetForTests();
    OpsMetrics.ResetForTests();
    AdminAuditLog.ClearForTests();
    ServerLifecycle.Configure(new OpsKitOptions { Version = "test" });
    ...
}
```

测试里可改写 `OpsLog.Info/Warning/Error = _ => { };` 静音日志。

## 9. 自定义 /ready 或 /healthCheck 路径

```csharp
new OpsKitOptions
{
    HealthPath = "/health/live",
    ReadyPath = "/health/ready",
    VersionPath = "/version",
    MetricsPath = "/metrics",
}
```

记得同步修改 K8s 清单里的 `readinessProbe.httpGet.path` / `livenessProbe.httpGet.path`、Dockerfile `HEALTHCHECK`、`monitoring/prometheus-scrape` 的 path 注解，以及 `deploy/scripts/*.sh` 内的 `/ready` `/healthCheck`（如不改脚本就保持默认路径）。
