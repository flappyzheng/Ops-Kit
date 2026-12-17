# OpsKit 部署与优雅发布使用说明

本目录提供通用模板与脚本，示例应用名统一为 `my-server`，端口统一为 `3000`（`/admin` 与探针同端口）。复制到你的项目中，把 `my-server`、镜像地址、业务环境变量替换掉即可。

## 0. 日常怎么用

| 场景 | 命令 | 说明 |
| --- | --- | --- |
| 本地冒烟 | `bash deploy/scripts/local-smoke.sh` | publish → 临时端口启动 → 查 `/healthCheck` `/ready` `/version` `/metrics` → `/internal/drain` 优雅退出 → 清理；`APP_PROJECT`/`APP_DLL` 指向你的项目 |
| 运维查询 | `bash deploy/scripts/admin-ops.sh health` / `status` / `overview` / `metrics` / `routes` / `audit 20` | curl 健康检查与管理端 API，默认 `HTTP_BASE=http://127.0.0.1:3000` |
| 排空/停机 | `admin-ops.sh drain 120 "发布排空"`；`shutdown 0` | 走管理端接口并记审计 |
| 调业务管理接口 | `admin-ops.sh call POST echo '{"a":1}'` | 对应 `registry.MapGet/MapPost` 注册的 `/admin/api/{path}` |
| 滚动发布 | `deploy/scripts/rolling-release.sh <image:tag>` | 可选迁移 Job → `set image` → `rollout status` → 容器内冒烟 `/ready` `/healthCheck` `/version` 状态 `Running`；失败自动回滚镜像 |
| 蓝绿发布 | `deploy/scripts/bluegreen-release.sh <image:tag>`；`--rollback` | 部署非活跃颜色 → 冒烟 → 切 Service `color` → 缩容旧颜色（preStop 排空） |
| 灰度发布 | `deploy/scripts/canary-release.sh <image:tag>`；`--promote` / `--rollback` | 按 `CANARY_STEPS`（默认 25,50,75）放大 canary 副本比例，每步 rollout + 容器内冒烟，观察 `CANARY_PAUSE_SECONDS` 后转正（`AUTO_PROMOTE=1`）或回滚 |
| 一条命令发布 | `RELEASE_MODE=rolling BUILD_IMAGE=1 REGISTRY=<registry>/<team> APP_NAME=my-server deploy/scripts/release.sh` | 校验 → `docker build/push` → 调对应发布脚本；`RELEASE_MODE=bluegreen|canary` 走蓝绿/灰度 |

### 脚本环境变量速查

| 变量 | 默认 | 说明 |
| --- | --- | --- |
| `NAMESPACE` | `default` | K8s 命名空间 |
| `APP_NAME` | `my-server` | 应用名（蓝绿 Deployment 为 `${APP_NAME}-blue/green`，迁移 Job 为 `${APP_NAME}-migration`） |
| `DEPLOYMENT` | `$APP_NAME` | 滚动部署 Deployment 名 |
| `SERVICE` | `$APP_NAME` | 蓝绿切流的 Service 名 |
| `CONTAINER` | `server` | 容器名 |
| `HTTP_PORT` | `3000` | 容器内业务/OpsKit HTTP 端口 |
| `ROLLOUT_TIMEOUT` | `300` | rollout 等待秒数 |
| `MIGRATION_TIMEOUT` | `180` | 迁移 Job 等待秒数 |
| `SKIP_MIGRATION` | `1` | 是否跳过迁移 Job；有迁移时设 `0` 并替换 `deploy/k8s/migration-job.yaml` 的命令 |
| `AUTO_ROLLBACK` | `1` | 滚动失败自动回滚镜像；蓝绿发布切流后自动缩容旧颜色 |
| `HTTP_BASE` / `ADMIN_BASE` / `ADMIN_PATH` / `ADMIN_USER` / `ADMIN_PASSWORD` | `http://127.0.0.1:3000` 等 | `admin-ops.sh` 用；生产务必显式传 `ADMIN_USER`/`ADMIN_PASSWORD` |
| `APP_PROJECT` / `APP_DLL` / `DOCKERFILE` / `REGISTRY` / `IMAGE_TAG` | 见脚本 | 构建与冒烟用 |
| `TOTAL_REPLICAS` / `CANARY_STEPS` / `CANARY_PAUSE_SECONDS` / `AUTO_PROMOTE` | 读取 stable 副本数 / `25,50,75` / `30` / `1` | 灰度发布用 |

## 1. 构建镜像

```bash
docker build -f deploy/docker/Dockerfile.template \
  --build-arg APP_PROJECT=samples/MinimalServer/MinimalServer.csproj \
  --build-arg APP_DLL=MinimalServer.dll \
  --build-arg GIT_SHA=$(git rev-parse --short HEAD) \
  -t <registry>/<team>/<app>:$(git rev-parse --short HEAD) .
```

- 镜像内注入 `OPS_VERSION=${GIT_SHA}`、`OPS_MODE=prod`、`OPS_DRAIN_TIMEOUT_SECONDS=120`、`ASPNETCORE_URLS=http://0.0.0.0:3000`。
- 安装 `curl` 供 `HEALTHCHECK` 与 K8s preStop 使用；`STOPSIGNAL SIGTERM`。
- 容器入口 `dotnet /app/${APP_DLL}`。

## 2. 准备 K8s 配置（滚动）

```bash
cp deploy/k8s/secret.example.yaml deploy/k8s/secret.yaml
# 修改 secret.yaml 中的真实密钥（不要提交 secret.yaml）
kubectl apply -f deploy/k8s/secret.yaml
# 先把 deploy/k8s/*.yaml 中 my-server / REPLACE_WITH_* 替换为真实名称与镜像仓库
kubectl apply -k deploy/k8s/
```

有数据库迁移时（幂等、只做前向兼容扩展）：

```bash
# 编辑 deploy/k8s/migration-job.yaml 的 image 与 args
kubectl delete job my-server-migration --ignore-not-found
kubectl apply -f deploy/k8s/migration-job.yaml
kubectl wait --for=condition=complete job/my-server-migration --timeout=180s
```

## 3. 健康检查与排空接口

| 接口 | 用途 | 说明 |
| --- | --- | --- |
| `GET /healthCheck` | liveness | 进程存活 + 可选 liveness 探针；保持返回 `{"status":"ok"}` |
| `GET /ready` | readiness | `Running` 且 readiness 探针通过 200；`Draining/Stopping` 或探针失败 503 + 原因 |
| `GET /version` | 版本/状态 | version/instance/state/uptimeSeconds/deadlineUnix/reason/timeoutSeconds/activeHttpRequests/drainCount/lastDrainDurationMs |
| `GET /metrics` | Prometheus | `opskit_server_info`、`opskit_server_uptime_seconds`、`opskit_server_lifecycle_state{state=...}`、`opskit_server_ready`、`opskit_http_active_requests`、`opskit_http_requests_total`、`opskit_drain_total`、`opskit_drain_last_duration_seconds`、`opskit_drain_timeout_seconds`、`opskit_drain_deadline_unix`、`opskit_process_*` 及业务 `RegisterGauge` 指标 |
| `POST /internal/drain?timeoutSec=120` | 本机 preStop | 仅 127.0.0.1/::1 可调，触发进入 Draining |
| `POST /internal/shutdown?timeoutSec=0` | 本机立即收尾 | 同上，默认立即收尾 |
| `POST /admin/api/lifecycle/drain` | 运维摘流 | Basic Auth；缺省用 `OPS_DRAIN_TIMEOUT_SECONDS` |
| `POST /admin/api/lifecycle/shutdown` | 运维停机 | Basic Auth；未传 `timeoutSec` 立即收尾 |
| `GET /admin/api/lifecycle/status` | 运维看状态 | Basic Auth |
| `GET /admin/api/overview` | 管理端总览 | Basic Auth；lifecycle/process/server/http/routes |

管理端 `/admin` 顶部有生命周期徽标，页签：**发布**（状态 + 超时/原因 + 开始排空/立即优雅停机）、**接口**（业务注册的自定义管理 API，可直接调用）、**审计**（最近操作记录，最新在前）。

`SIGTERM` / `SIGINT` 由 `RegisterOpsKitSignals()` 统一转为 `BeginDrain`，因此 K8s 删除 Pod、`docker stop`、本地 Ctrl+C 都走同一套排空流程。

## 4. 发布流程

**滚动更新**（`deploy/k8s/`）：

1. 迁移 Job（如有）；
2. `kubectl set image deployment/my-server server=<image:tag>`（或 kustomize 改 tag 后 apply）；
3. 新 Pod `/ready` 200 后接流量；
4. 旧 Pod 收到 SIGTERM + preStop `POST /internal/drain` → Draining → `/ready` 503 摘流 → 业务 drain handler（通知在线玩家、刷盘、等房间）→ 收尾（等在途 HTTP 归零）→ Host 关闭 → 退出；
5. 回滚：`kubectl rollout undo deployment/my-server`（数据只做兼容扩展，无需回滚）。

**蓝绿发布**（`deploy/k8s/bluegreen/`，零停机切流）：

```bash
# 初始 blue=2 副本、green=0，Service 选 color=blue
kubectl apply -k deploy/k8s/bluegreen/
deploy/scripts/bluegreen-release.sh <image:tag>   # 部署 green → 冒烟 → 切流 → 缩容 blue（preStop 排空）
deploy/scripts/bluegreen-release.sh --rollback    # 切回非活跃颜色
```

两套 Deployment 共享 ConfigMap/Secret；Service 通过 `selector.color` 唯一选流；脚本对目标颜色先做 `/ready`、`/healthCheck`、`/version` 冒烟，任一步失败都不切流并缩容目标颜色。

**灰度发布**（`deploy/k8s/canary/`，按副本比例切流）：

```bash
kubectl apply -k deploy/k8s/canary/             # stable=4 副本运行、canary=0、Service 同时选中 stable/canary
CANARY_STEPS=25,50,75 CANARY_PAUSE_SECONDS=30 deploy/scripts/canary-release.sh <image:tag>
deploy/scripts/canary-release.sh --promote     # 把 canary 镜像转正到 stable 并缩容 canary
deploy/scripts/canary-release.sh --rollback    # 缩容 canary 到 0，stable 不受影响
```

灰度按 canary 副本数 / 总副本数近似切流（`TOTAL_REPLICAS` 默认读取 stable 当前副本数，建议 ≥4；需要 10% 粒度可设 `TOTAL_REPLICAS=10 CANARY_STEPS=10,30,50`）。每步先 `rollout status` 等 canary 就绪，再在容器内冒烟 `/ready` `/healthCheck` `/version` 含 `Running`，失败或未就绪自动回滚（canary 缩 0、stable 恢复原副本数）。观察期后 `AUTO_PROMOTE=1` 自动转正，`AUTO_PROMOTE=0` 停留在最后一步等待人工 `--promote` / `--rollback`。

## 5. 监控与告警

- `deploy/monitoring/prometheus-scrape.example.yaml`：按 Pod 注解 `prometheus.io/scrape/port/path` 抓取 `:3000/metrics`（Deployment 与蓝绿模板已带注解）。
- `deploy/monitoring/prometheus-rules.example.yaml`：不可抓取、Running 但 ready=0、Draining 超过 10 分钟、排空耗时过长、在途 HTTP 过高、进程重启频繁等告警规则示例。
- 业务指标通过 `OpsMetrics.RegisterGauge("lobby_sessions", "在线会话数", () => count)` 暴露为 `opskit_lobby_sessions`（场景不可用/超时返回 `null` 时输出 `NaN`）。

## 6. 上线前检查

- `OPS_ADMIN_ACCOUNTS`（或 `OPS_ADMIN_USER`+`OPS_ADMIN_PASSWORD`）已从 Secret 注入；生产不配账号管理端会被禁用；
- `/admin` 不直接暴露公网（Ingress 白名单 / 内网堡垒机 / 独立端口）；
- `terminationGracePeriodSeconds`（180）> `OPS_DRAIN_TIMEOUT_SECONDS`（120）；
- pod 已注入 `POD_NAME`（`OpsKit` 自动用作实例标识），或显式配置 `OPS_INSTANCE_ID`；
- `OPS_VERSION` 已由镜像构建注入（发布脚本的 `/version` 冒烟依赖 `state=Running`）；
- readiness 探针已通过 `ServerLifecycle.SetReadinessProbe` 接入关键依赖（数据库/下游）。
