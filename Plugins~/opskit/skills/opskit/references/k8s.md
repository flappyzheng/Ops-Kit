# OpsKit 部署套件参考（deploy/）

仓库 `deploy/` 下全部是通用模板，默认应用名 `my-server`、HTTP 端口 `3000`（业务、探针、`/admin` 同端口）。复制到项目中后把 `my-server`、`REPLACE_WITH_*`、业务环境变量替换为真实值。

## 1. 目录

```
deploy/
  README.md                       部署与发布说明
  docker/Dockerfile.template      .NET 10 多阶段构建模板
  k8s/
    deployment.yaml               滚动发布（preStop 排空 + 探针 + Prometheus 注解）
    service.yaml                  ClusterIP :3000
    configmap.yaml                OPS_MODE/OPS_DRAIN_TIMEOUT_SECONDS/OPS_VERSION/业务配置
    secret.example.yaml           OPS_ADMIN_ACCOUNTS 等（复制为 secret.yaml，不要提交）
    pdb.yaml                      PodDisruptionBudget minAvailable: 1
    migration-job.yaml            发布前迁移 Job 模板（GET/可选）
    kustomization.yaml
    bluegreen/
      deployment-blue.yaml        my-server-blue（replicas 2）
      deployment-green.yaml       my-server-green（replicas 0）
      service.yaml                按 selector.color 切流
      kustomization.yaml
  monitoring/
    prometheus-scrape.example.yaml   按 Pod 注解抓取 /metrics
    prometheus-rules.example.yaml    opskit_* 告警规则
  ci/gitlab-ci.example.yml        verify + package 示例
  scripts/
    admin-ops.sh                  运维命令行
    rolling-release.sh            滚动发布
    bluegreen-release.sh          蓝绿发布 / 回滚
    local-smoke.sh                本地 publish+启动+探针+drain 冒烟
    release.sh                    校验 →（可选）build/push → 滚动/蓝绿
```

## 2. Dockerfile 模板

```bash
docker build -f deploy/docker/Dockerfile.template \
  --build-arg APP_PROJECT=samples/MinimalServer/MinimalServer.csproj \
  --build-arg APP_DLL=MinimalServer.dll \
  --build-arg GIT_SHA=$(git rev-parse --short HEAD) \
  -t <registry>/<team>/<app>:$(git rev-parse --short HEAD) .
```

- build 阶段：`mcr.microsoft.com/dotnet/sdk:10.0`，`dotnet publish ${APP_PROJECT} -c Release -o /app/publish /p:UseAppHost=false`。
- runtime 阶段：`mcr.microsoft.com/dotnet/aspnet:10.0`，装 `curl ca-certificates tzdata`，时区 `Asia/Shanghai`。
- 默认 ENV：`OPS_VERSION=${GIT_SHA}`、`OPS_MODE=prod`、`OPS_DRAIN_TIMEOUT_SECONDS=120`、`HTTP_PORT=3000`、`APP_DLL=${APP_DLL}`、`ASPNETCORE_URLS=http://0.0.0.0:3000`。
- `EXPOSE 3000`；`HEALTHCHECK` 调 `/healthCheck`；`STOPSIGNAL SIGTERM`；`ENTRYPOINT ["sh","-c","exec dotnet \"/app/${APP_DLL}\""]`。
- 有迁移工具时在 build 阶段额外 publish 到 `/app/publish/migration`，并把 `migration-job.yaml` 的 `args` 换成你的迁移命令。

## 3. K8s 滚动发布

`deployment.yaml` 关键字段：

- `replicas: 2`，`strategy.rollingUpdate: {maxUnavailable: 0, maxSurge: 1}`。
- `terminationGracePeriodSeconds: 180`（必须 > `OPS_DRAIN_TIMEOUT_SECONDS` 120 + 收尾时间）。
- `envFrom`: `my-server-config` ConfigMap + `my-server-secret` Secret；`env` 注入 `POD_NAME`（字段引用 `metadata.name`）。
- `ports: [{name: http, containerPort: 3000}]`。
- `readinessProbe: GET /ready :http`，`periodSeconds: 2, failureThreshold: 1`（Draining 立即 503 摘流）。
- `livenessProbe: GET /healthCheck :http`，`initialDelaySeconds: 20, periodSeconds: 10, failureThreshold: 3`。
- `lifecycle.preStop.exec`：`curl -fsS -X POST "http://127.0.0.1:${HTTP_PORT:-3000}/internal/drain?timeoutSec=${OPS_DRAIN_TIMEOUT_SECONDS:-120}" || true`。
- Pod 注解：`prometheus.io/scrape: "true"`、`prometheus.io/port: "3000"`、`prometheus.io/path: "/metrics"`。

部署：

```bash
cp deploy/k8s/secret.example.yaml deploy/k8s/secret.yaml   # 编辑真实密钥
kubectl apply -f deploy/k8s/secret.yaml
kubectl apply -k deploy/k8s/                                # 先替换 kustomization namespace / 镜像仓库名 / tag
```

> `/admin` 与业务同端口，由 `OpsKitMiddleware` 直接拦截（不进入你的路由）。不要把 `/admin` 暴露到公网：用 Ingress 白名单 / 内网 Service / 堡垒机；或把 `OpsKitOptions.AdminPath` 改成内部专用路径并只对内部 LB 暴露。

## 4. 蓝绿发布

- 两套 Deployment：`${APP_NAME}-blue`（初始 2 副本）、`${APP_NAME}-green`（初始 0 副本），标签 `app: ${APP_NAME}, color: blue|green`，共享 ConfigMap/Secret。
- Service `selector: {app: ${APP_NAME}, color: blue}`，通过 `kubectl patch svc ... -p '{"spec":{"selector":{"app":"...","color":"green"}}}'` 切流。
- 初始化：`kubectl apply -k deploy/k8s/bluegreen/`。
- 发布：`APP_NAME=my-server NAMESPACE=default deploy/scripts/bluegreen-release.sh <image:tag>`。
  1. 迁移 Job（`SKIP_MIGRATION=0` 时）；
  2. `set image` + `scale replicas=<active 的副本数或 2>` 拉起非活跃颜色；
  3. `rollout status` 等待就绪，失败 `scale 0` 并退出（旧颜色不受影响）；
  4. 容器内冒烟 `/ready` `/healthCheck` `/version` 包含 `"state":"Running"`，失败不切流；
  5. `patch svc` 切流到目标颜色；
  6. `AUTO_ROLLBACK=1` 时缩容旧颜色到 0（Pod 终止走 preStop 排空），轮询旧 Pod 消失（`deadline = now + ROLLOUT_TIMEOUT`）；
  7. 回滚：`deploy/scripts/bluegreen-release.sh --rollback`（切回非活跃颜色，不跑迁移）。

## 5. 脚本环境变量

### rolling-release.sh `<image:tag>`

| 变量 | 默认 | 说明 |
| --- | --- | --- |
| `NAMESPACE` | `default` | 命名空间 |
| `DEPLOYMENT` | `my-server` | Deployment 名 |
| `APP_NAME` | `$DEPLOYMENT` | 迁移 Job 名前缀（`${APP_NAME}-migration`） |
| `CONTAINER` | `server` | 容器名 |
| `HTTP_PORT` | `3000` | 容器内冒烟端口 |
| `ROLLOUT_TIMEOUT` | `300` | `rollout status` 超时秒数 |
| `MIGRATION_TIMEOUT` | `180` | 迁移 Job 超时秒数 |
| `SKIP_MIGRATION` | `1` | `0` 时先跑 `deploy/k8s/migration-job.yaml`（替换 `REPLACE_WITH_IMAGE` 与 Job 名） |
| `AUTO_ROLLBACK` | `1` | 失败自动 `set image` 回旧镜像 |

### bluegreen-release.sh `<image:tag> | --rollback`

| 变量 | 默认 | 说明 |
| --- | --- | --- |
| `NAMESPACE` | `default` | 命名空间 |
| `APP_NAME` | `my-server` | Deployment 为 `${APP_NAME}-blue/green`，Pod 标签 `app=${APP_NAME}` |
| `SERVICE` | `$APP_NAME` | 切流 Service 名 |
| `CONTAINER` | `server` | 容器名 |
| `REPLICAS` | 当前活跃颜色的副本数（为空/0 → 2） | 目标颜色副本数 |
| `HTTP_PORT` | `3000` | 容器内冒烟端口 |
| `ROLLOUT_TIMEOUT` / `MIGRATION_TIMEOUT` / `SKIP_MIGRATION` / `AUTO_ROLLBACK` / `JOB_NAME` | 同上 | `AUTO_ROLLBACK=0` 时切流后不缩容旧颜色 |

### admin-ops.sh

| 变量 | 默认 | 说明 |
| --- | --- | --- |
| `HTTP_BASE` | `http://127.0.0.1:${HTTP_PORT:-3000}` | 业务/探针/指标地址 |
| `ADMIN_BASE` | `$HTTP_BASE` | 管理端地址（独立端口时覆盖） |
| `ADMIN_PATH` | `/admin` | 管理端前缀 |
| `ADMIN_USER` / `ADMIN_PASSWORD` | `admin` / `admin123` | Basic Auth（生产务必显式传） |

命令：`health`、`version`、`status`、`overview`、`metrics`、`routes`、`audit [limit]`、`drain [timeoutSec] [reason]`、`shutdown [timeoutSec] [reason]`、`call GET|POST <apiPath> [json]`。

### local-smoke.sh

| 变量 | 默认 | 说明 |
| --- | --- | --- |
| `APP_PROJECT` | `samples/MinimalServer/MinimalServer.csproj` | 要 publish 的项目 |
| `APP_DLL` | `MinimalServer.dll` | 入口 dll |
| `SMOKE_HTTP_PORT` | `3300` | 临时端口（通过 `ASPNETCORE_URLS` 注入） |
| `SMOKE_DRAIN_TIMEOUT` | `2` | 排空超时 |
| `KEEP_SMOKE_DIR` | `0` | `1` 保留临时目录 |
| `DOTNET_BIN` | 自动找用户级 `.NET 10` 或 `dotnet` | 覆盖 SDK 路径 |

流程：publish → `OPS_MODE=local OPS_VERSION=smoke` 启动 → 等 `/healthCheck` → 校验 `/healthCheck` `/ready` `/version`（含 `"state":"Running"`） `/metrics`（`opskit_server_ready 1`）→ `POST /internal/drain?timeoutSec=2` → 等进程退出 → 清理。

### release.sh

```bash
RELEASE_MODE=rolling BUILD_IMAGE=1 REGISTRY=<registry>/<team> APP_NAME=my-server deploy/scripts/release.sh
RELEASE_MODE=bluegreen IMAGE=<image:tag> SKIP_VERIFY=1 deploy/scripts/release.sh
deploy/scripts/release.sh --rollback
```

- `BUILD_IMAGE=1` 时按 `DOCKERFILE`（默认 `deploy/docker/Dockerfile.template`）与 `APP_PROJECT` / `APP_DLL` / `TAG`（`IMAGE_TAG` 或 git 短 sha）`docker build` + `docker push`。
- `SKIP_VERIFY=1` 跳过本地 `tests/OpsKit.Verify`。
- 其它变量透传给 `rolling-release.sh` / `bluegreen-release.sh`。

## 6. 监控

- `deploy/monitoring/prometheus-scrape.example.yaml`：`kubernetes_sd_configs role: pod`，按 `prometheus.io/scrape/path/port` 注解放重写地址，附加 `namespace/pod/app/color` 标签。把 `job_name` 改为你的应用名。
- `deploy/monitoring/prometheus-rules.example.yaml`：`OpsKitServerDown`、`OpsKitServerNotReady`、`OpsKitServerDrainingTooLong`、`OpsKitServerDrainSlow`、`OpsKitServerHttpActiveRequestsHigh`、`OpsKitServerRestartLoop`，表达式按 `opskit_` 前缀与 `job="my-server"` 编写，按实际阈值/前缀/job 调整。
- 业务指标用 `OpsMetrics.RegisterGauge` 注册后自动出现在 `/metrics`。

## 7. 上线检查清单

- [ ] `OPS_MODE=prod` + `OPS_ADMIN_ACCOUNTS` 已在 Secret 注入（或接受管理端禁用）
- [ ] `OPS_VERSION` 已注入（镜像构建参数 `GIT_SHA`）
- [ ] `terminationGracePeriodSeconds` > `OPS_DRAIN_TIMEOUT_SECONDS` + 收尾时间
- [ ] `POD_NAME` 已注入（实例标识）
- [ ] readiness 探针通过 `SetReadinessProbe` 接入关键依赖
- [ ] drain handler 遵守传入 timeout，不无限等待
- [ ] `/admin` 未暴露公网
- [ ] Prometheus 能抓到 `opskit_server_ready`、`opskit_server_lifecycle_state`
- [ ] `bash deploy/scripts/local-smoke.sh` 通过
