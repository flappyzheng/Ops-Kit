# Changelog

## 1.1.0

### 新增

- **OpsKit.Fantasy**（net10.0，引用 `Fantasy-Next.Server` 1.0.5）：Fantasy-Next 服务端接入适配层
  - `OpsKitHttpLifecycle`：`HttpLifecycle` 基类，自动调用 `UseOpsKit(CreateOptions(), registry => RegisterAdmin(registry, scene))`；业务只需重写 `CreateOptions` / `RegisterAdmin`。
  - `OpsKitFantasyLog.BridgeToFantasyLog()`：把 `OpsLog.Info/Warning/Error` 桥接到 `Fantasy.Log`（未初始化时回落控制台）。
  - `SceneThread.RunAsync(scene, action, onError)`：把后台线程工作 `Post` 回 Fantasy Scene 线程并等待完成，异常走 `onError`，不抛出；供 `ServerLifecycle` drain handler 等回调使用。

## 1.0.0

首个版本：任意 .NET 服务即插即用的管理端 + 优雅发布 + 健康探针 + Prometheus 指标 + K8s 部署套件。

### 新增

- **OpsKit.Core**（netstandard2.1，零依赖）
  - `ServerLifecycle`：`Running → Draining → Stopping → Stopped` 状态机；`BeginDrain`、drain handler（超时 + 10s 保护）、graceful stop / stopping handler、shutdown callback、liveness/readiness 探针、`RegisterOpsKitSignals` 配套。
  - `AdminAuth`：Basic Auth（SHA256 常量时间比较），`OPS_ADMIN_ACCOUNTS` / `OPS_ADMIN_USER+OPS_ADMIN_PASSWORD` / 非生产默认 `admin/admin123` / 生产未配置账号自动禁用 / `OPS_ADMIN_DISABLE`。
  - `AdminAuditLog`：内存环形缓冲 + 日志输出，参数/消息截断。
  - `OpsMetrics`：HTTP 在途/总请求计数、Prometheus 文本输出（server/lifecycle/drain/http/process 指标）、`RegisterGauge` 业务 Gauge、可配置前缀。
  - `ProcessMetrics`：CPU%、工作集/私有内存、GC 堆、线程数、运行时长。
  - `OpsKitOptions`：环境变量前缀、路径、标题、超时、指标前缀、审计容量等。
- **OpsKit.AspNetCore**（net10.0）
  - `UseOpsKit(options, configureRegistry)` 一行接入；`RegisterOpsKitSignals()`；`WaitForActiveRequestsAsync`。
  - 统一中间件：`/healthCheck` `/ready` `/version` `/metrics` `/internal/drain` `/internal/shutdown` `/admin` `/admin/api/*`，支持自定义 GET/POST 管理接口。
  - 内嵌管理面板（发布/接口/审计三个页签，Basic Auth，自动刷新）。
- **deploy/**：Dockerfile 模板、K8s 滚动/蓝绿清单（含 preStop 排空、就绪/存活探针、Prometheus 注解、PDB、迁移 Job）、运维/发布/蓝绿/冒烟/一键发布脚本、Prometheus 抓取与告警规则、GitLab CI 示例。
- **samples/MinimalServer**：最小接入示例。
- **tests/OpsKit.Verify**：单元测试 + 真实 Kestrel HTTP 集成测试。
- **Plugins~/opskit**：AI Agent skill（安装提示 + 技能文档 + 参考手册）。
