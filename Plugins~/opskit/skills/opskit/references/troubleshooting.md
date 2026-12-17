# OpsKit 排错

按症状定位。先看 `/version`、`/ready`、管理端 `overview` 与进程日志中的 `[OpsKit]` / `[Lifecycle]` / `[Admin]` 行。

## 接入与运行

| 症状 | 可能原因 | 处理 |
| --- | --- | --- |
| 编译找不到 `UseOpsKit` / `OpsKitOptions` | 没 `using OpsKit.AspNetCore;` / 没引用 AspNetCore 工程 | `ProjectReference` 指向 `src/OpsKit.AspNetCore/OpsKit.AspNetCore.csproj`；Core-only 用 `using OpsKit;` |
| 目标框架不是 net10.0 编译报框架不兼容 | `OpsKit.AspNetCore` 面向 net10.0 | 把 `OpsKit.AspNetCore.csproj` 的 `TargetFramework` 改成项目对应版本（如 `net8.0`）；Core 是 netstandard2.1 无此问题 |
| 访问 `/healthCheck` 返回业务 404 | `UseOpsKit` 没调，或放在了 `UseRouting/MapXxx` 之后（端点先命中） | 把 `app.UseOpsKit(...)` 放在 `app.MapGet(...)` 之前或顶部 |
| 自定义管理接口一直进不到 OpsKit | 同上；或路径不在 `/admin/api/` 下 | 路径是 `registry.MapGet("xxx")` → `/admin/api/xxx` |
| 启动报端口占用 | 默认 `HTTP_PORT=3000` 被占用 | 设 `HTTP_PORT` / `ASPNETCORE_URLS` 换端口；本地冒烟用 `SMOKE_HTTP_PORT` |

## 鉴权（401 / 403 / 404）

| 症状 | 原因 | 处理 |
| --- | --- | --- |
| `/admin` 404，但业务正常 | 管理端被禁用：`OPS_MODE=prod` 且未配置账号，或 `OPS_ADMIN_DISABLE=1`，或 `AllowDefaultAdminAccountInNonProd=false` 且未配账号 | 配置 `OPS_ADMIN_ACCOUNTS='user:pass'`（或 `OPS_ADMIN_USER`+`OPS_ADMIN_PASSWORD`）；本地用 `OPS_MODE=local`；看启动日志 `[OpsKit] 管理端已禁用...` |
| `/admin` 401 且页面提示需要管理员账号 | 没带 `Authorization` 头 | 浏览器会弹 Basic Auth 框；curl 加 `-u user:pass` |
| `/admin` 401 且提示账号或密码错误 | 账号密码不对；账号里含 `:` 或空格；`ADMIN_ACCOUNTS` 解析失败 | 格式 `user:pass,user2:pass2`（按第一个 `:` 分隔）；看启动日志 `[OpsKit] 管理端已启用 /admin，账号：...` |
| 非生产可以用 `admin/admin123`，上线后提示 404 | 生产默认禁用是刻意行为 | 生产必须显式注入 `OPS_ADMIN_ACCOUNTS` |
| `/internal/drain` 403 | 请求来源不是回环地址（`127.0.0.1`/`::1`） | 只在容器/本机内调用；外部运维走 `/admin/api/lifecycle/drain` |
| `/internal/drain` 被反向代理后 403 | 代理改写了来源 IP | 不要把 `/internal/*` 暴露到代理外；由 preStop 本机直接调 |
| 跨账号密码可登录 | 同密码不存在的用户 | 不会发生：按 username 查表后对密码做 SHA256 + `FixedTimeEquals`；若真遇到检查是否有代理缓存了 Authorization 头 |

## 生命周期 / 优雅退出

| 症状 | 原因 | 处理 |
| --- | --- | --- |
| 收到 SIGTERM 进程不退出 | 没调用 `RegisterOpsKitSignals()`；或没设置 `ConfigureShutdownCallback`；或主流程没等该回调 | 调用 `using var s = OpsKitHostExtensions.RegisterOpsKitSignals();`；`ServerLifecycle.ConfigureShutdownCallback(() => exit.Cancel())`；主流程 `await Task.Delay(Timeout.Infinite, exit.Token)` 后 `MarkStopped(); await app.StopAsync()` |
| 收到 SIGTERM 进程直接退出，没排空 | 没调 `RegisterOpsKitSignals()`，.NET 控制台 Lifetime 默认直接停机；或 K8s 没配 preStop | 注册信号；K8s 清单加 preStop `/internal/drain` |
| `docker stop` 立刻退出 | 容器 `STOPSIGNAL` 不是 SIGTERM 或入口 shell 吞信号 | 入口用 `exec dotnet ...`（模板已用）；确认 `STOPSIGNAL SIGTERM` |
| 调了 drain 但 `/ready` 还是 200 | `/ready` 不是 OpsKit 的路径（被业务路由覆盖）或自定义了 `ReadyPath` 但探针没改 | 检查 `OpsKitOptions.ReadyPath` 与 K8s 探针路径一致 |
| `/ready` 一直 503 但 Phase=Running | `SetReadinessProbe` 返回 false 或抛异常 | 看 `/ready` 的 `reason`（`readiness probe failed` / `readiness probe threw: xxx`） |
| 排空很久才退出 | drain handler 一直等到 timeout；或 graceful stop 等在途请求（最多 5s）；或业务自己的 `app.StopAsync` 慢 | 看日志 `[Lifecycle] 排空完成...耗时 Xms`；handler 遵守传入 timeout；确保 `terminationGracePeriodSeconds` 足够 |
| 排空日志报「超过保护时间 Xs，继续退出」 | drain handler 超过 `timeout + 10s` 未返回 | handler 内部用传入的 timeout 构造 CancellationToken，不要无限等待 |
| drain handler 抛异常后进程没退出 | 不会：异常会记日志并继续 graceful stop/stopping/shutdown | 如果确实没退出，检查 shutdown callback 是否为空、主流程是否等待它 |
| 重复 drain 没反应 | 设计如此：只有 `Running` 能进入排空，重复调用返回 `started:false` | 正常；`drainCount` 只增一次 |
| 管理端 overview 的 `drainCount` 每次调用递增？ | 不会；`drainCount` 只在成功 BeginDrain 时 +1 | 检查是否有多个入口在调 drain |
| `lastDrainDurationMs` 为 -1 | 还没排空过，或正在排空中 | 正常；排空完成后为毫秒数（≥0） |
| 单元测试互相污染 | `ServerLifecycle`、`OpsMetrics`、`AdminAuditLog` 是静态状态 | 每个测试前后 `ServerLifecycle.ResetForTests(); OpsMetrics.ResetForTests(); AdminAuditLog.ClearForTests();` 并清理 `OPS_*` 环境变量 |

## 指标 / 日志

| 症状 | 原因 | 处理 |
| --- | --- | --- |
| `/metrics` 里没有业务指标 | 没 `RegisterGauge` 或注册在别的进程/没执行到 | 启动时注册；指标名不带前缀（`rooms` → `opskit_rooms`） |
| 业务指标是 `NaN` | 回调返回 `null` 或抛异常 | 看回调实现（场景不可用/超时）；本身是设计行为 |
| 指标名/前缀不对 | 默认 `opskit_` | 看 `OpsKitOptions.MetricPrefix`；旧项目设 `MetricPrefix="svc_"` |
| `/metrics` 里 `opskit_server_info{version=...}` 是 `1.0.0.0` | 没设 `OPS_VERSION` 且程序集版本是默认 | 镜像注入 `OPS_VERSION=${GIT_SHA}` 或 `OpsKitOptions.Version` |
| `instance` 是 `机器名:pid` 而不是 Pod 名 | 没注入 `POD_NAME` 且没设 `OPS_INSTANCE_ID` | K8s Deployment 注入 `POD_NAME` down-ward API（模板已加） |
| 审计为空 | 还没执行过 POST；或 `limit` 被夹到 capacity；或用 GET 调用 | POST（排空/停机/自定义 POST）才记审计；重启后内存审计清空 |
| 审计里 `args` 被截断到 2000 / `message` 1000 | 设计如此 | 需要全文请查业务日志（`[Admin] audit ...` 同一行也包含截断后内容） |
| 中文日志乱码（Windows 控制台） | 控制台代码页不是 UTF-8 | `chcp 65001` 或以日志文件查看；不影响功能 |

## 发布脚本 / K8s

| 症状 | 原因 | 处理 |
| --- | --- | --- |
| `bluegreen-release.sh` 报「Service ... 未设置 color=blue\|green 选择器」 | 没先 `kubectl apply -k deploy/k8s/bluegreen/` 或用了滚动部署的 Service | 按 bluegreen 模板初始化 |
| `rolling-release.sh` 报找不到 job | 用了 `SKIP_MIGRATION=0` 但 `migration-job.yaml` 的 Job 名仍是 `my-server-migration`、`APP_NAME` 不一致 | `JOB_NAME`/`APP_NAME` 对齐；或没有迁移直接 `SKIP_MIGRATION=1`（默认） |
| 迁移 Job 一直跑 `echo 'no migration configured'` | 用的是模板占位命令 | 编辑 `deploy/k8s/migration-job.yaml` 的 `args` 为真实迁移命令 |
| 滚动发布失败回滚了 | 新 Pod `/ready` 未通过、或容器内冒烟失败（`/version` 没含 `"state":"Running"`、`curl` 不存在、端口不对） | `kubectl -n <ns> describe pod` 看探针失败原因；确认镜像装了 curl、`HTTP_PORT` 与程序监听一致、`OpsKitOptions.ReadyPath` 默认 `/ready` |
| 蓝绿切流后旧 Pod 一直 Running 不消失 | 排空时间超过 `terminationGracePeriodSeconds` 被强杀前状态/或还处于 Running 但正在 Terminating（`--field-selector=status.phase=Running` 仍算） | 正常会等；检查旧颜色 Pod 的 drain 日志与 `terminationGracePeriodSeconds` > `OPS_DRAIN_TIMEOUT_SECONDS`；脚本超时后会提示手动检查 |
| 蓝绿回滚切不到流量 | 之前已把旧颜色缩到 0，回滚脚本会拉起它并扩回副本数 | 确认旧颜色 Deployment 存在、镜像还在仓库；`ACTIVE` 由 Service `color` 决定，目标是另一个颜色 |
| 镜像里 `/app/${APP_DLL}` 找不到 | `APP_DLL` 构建参数与 `dotnet publish` 产物名不一致 | 设 `--build-arg APP_DLL=<AssemblyName>.dll`；默认 `MinimalServer.dll` 只适用于示例 |
| 容器 `HEALTHCHECK` 失败 | 镜像没装 curl、端口不是 3000 而没设 `HTTP_PORT` | 模板已装 curl；自定义端口时设 `HTTP_PORT` |

## 本地冒烟（local-smoke.sh）

| 症状 | 处理 |
| --- | --- |
| 找不到 dotnet | 设 `DOTNET_BIN` 指向 .NET 10 SDK；脚本会优先用 `~/AppData/Local/Microsoft/dotnet/dotnet.exe` |
| 进程提前退出 | 看脚本打印的日志尾部；常见是端口占用（换 `SMOKE_HTTP_PORT`）或示例 dll 名不对（`APP_DLL`） |
| `/metrics` 缺少 `opskit_server_ready 1` | 换过 `MetricPrefix`；冒烟脚本针对默认 `opskit_`，自定义前缀请同步改脚本 |
| 进程没有在超时内退出 | 示例的 shutdown callback/信号没生效，或 `RegisterOpsKitSignals` 没调用；看临时日志（`KEEP_SMOKE_DIR=1` 保留） |
