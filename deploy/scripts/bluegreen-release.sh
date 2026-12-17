#!/usr/bin/env bash
# 蓝绿发布脚本：部署非活跃颜色 → 等 readiness → 容器内冒烟 → 切换 Service color 选择器 → 缩容旧颜色（Pod 终止触发 preStop 排空）。
# 用法：
#   deploy/scripts/bluegreen-release.sh <image:tag>   发布新版本到当前非活跃颜色
#   deploy/scripts/bluegreen-release.sh --rollback    切回当前非活跃颜色（保留其原镜像），不执行迁移
# 前置：按 deploy/k8s/bluegreen/ 部署 <APP_NAME>-blue / <APP_NAME>-green / <APP_NAME> Service（初始 blue 运行、green=0）。
# 可选环境变量：NAMESPACE=default APP_NAME=my-server SERVICE=$APP_NAME CONTAINER=server REPLICAS=2 HTTP_PORT=3000
#   ROLLOUT_TIMEOUT=300 MIGRATION_TIMEOUT=180 SKIP_MIGRATION=1 AUTO_ROLLBACK=1
set -euo pipefail

usage() {
  echo "用法: $0 <image:tag> | --rollback" >&2
  echo "环境变量: NAMESPACE APP_NAME SERVICE CONTAINER REPLICAS HTTP_PORT ROLLOUT_TIMEOUT MIGRATION_TIMEOUT SKIP_MIGRATION AUTO_ROLLBACK" >&2
}

ROLLBACK=0
if [ "${1:-}" = "--rollback" ]; then
  ROLLBACK=1
  shift
fi
IMAGE="${1:-${IMAGE:-}}"
if [ "$ROLLBACK" = "0" ] && [ -z "$IMAGE" ]; then
  usage
  exit 2
fi

NAMESPACE="${NAMESPACE:-default}"
APP_NAME="${APP_NAME:-my-server}"
SERVICE="${SERVICE:-$APP_NAME}"
CONTAINER="${CONTAINER:-server}"
ROLLOUT_TIMEOUT="${ROLLOUT_TIMEOUT:-300}"
MIGRATION_TIMEOUT="${MIGRATION_TIMEOUT:-180}"
AUTO_ROLLBACK="${AUTO_ROLLBACK:-1}"
SKIP_MIGRATION="${SKIP_MIGRATION:-1}"
HTTP_PORT="${HTTP_PORT:-3000}"
JOB_NAME="${JOB_NAME:-${APP_NAME}-migration}"
REPLICAS="${REPLICAS:-}"
REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"

command -v kubectl >/dev/null 2>&1 || { echo "缺少 kubectl" >&2; exit 1; }

ACTIVE="$(kubectl -n "$NAMESPACE" get svc "$SERVICE" -o jsonpath='{.spec.selector.color}' 2>/dev/null || true)"
if [ "$ACTIVE" != "blue" ] && [ "$ACTIVE" != "green" ]; then
  echo "[bluegreen] Service $SERVICE 未设置 color=blue|green 选择器（当前: '${ACTIVE}'），请先按 deploy/k8s/bluegreen/ 初始化" >&2
  exit 1
fi
if [ "$ACTIVE" = "blue" ]; then TARGET="green"; else TARGET="blue"; fi
ACTIVE_DEPLOY="${APP_NAME}-$ACTIVE"
TARGET_DEPLOY="${APP_NAME}-$TARGET"

if [ -z "$REPLICAS" ]; then
  REPLICAS="$(kubectl -n "$NAMESPACE" get deployment "$ACTIVE_DEPLOY" -o jsonpath='{.spec.replicas}' 2>/dev/null || true)"
  if [ -z "$REPLICAS" ] || [ "$REPLICAS" = "0" ]; then REPLICAS=2; fi
fi

echo "[bluegreen] active=$ACTIVE target=$TARGET replicas=$REPLICAS image=${IMAGE:-<keep>}"

if [ "$ROLLBACK" = "0" ] && [ "$SKIP_MIGRATION" != "1" ]; then
  echo "[bluegreen] 执行迁移 Job $JOB_NAME"
  kubectl -n "$NAMESPACE" delete job "$JOB_NAME" --ignore-not-found >/dev/null
  sed "s|REPLACE_WITH_IMAGE|$IMAGE|g; s|name: my-server-migration|name: $JOB_NAME|g" \
    "$REPO_ROOT/deploy/k8s/migration-job.yaml" | kubectl -n "$NAMESPACE" apply -f -
  kubectl -n "$NAMESPACE" wait --for=condition=complete "job/$JOB_NAME" --timeout="${MIGRATION_TIMEOUT}s"
fi

ABORT_TARGET=0
abort_target() {
  if [ "$ABORT_TARGET" = "1" ]; then
    kubectl -n "$NAMESPACE" scale deployment "$TARGET_DEPLOY" --replicas=0 || true
  fi
}

if [ "$ROLLBACK" = "0" ]; then
  kubectl -n "$NAMESPACE" set image deployment/"$TARGET_DEPLOY" "$CONTAINER"="$IMAGE"
fi
kubectl -n "$NAMESPACE" scale deployment/"$TARGET_DEPLOY" --replicas="$REPLICAS"
ABORT_TARGET=1

if ! kubectl -n "$NAMESPACE" rollout status deployment/"$TARGET_DEPLOY" --timeout="${ROLLOUT_TIMEOUT}s"; then
  echo "[bluegreen] 目标版本未就绪，放弃切流（旧版本 $ACTIVE 不受影响）" >&2
  abort_target
  exit 1
fi

echo "[bluegreen] 目标颜色容器内冒烟检查"
if ! kubectl -n "$NAMESPACE" exec deployment/"$TARGET_DEPLOY" -c "$CONTAINER" -- \
  sh -c "curl -fsS http://127.0.0.1:${HTTP_PORT}/ready >/dev/null && curl -fsS http://127.0.0.1:${HTTP_PORT}/healthCheck >/dev/null && curl -fsS http://127.0.0.1:${HTTP_PORT}/version | grep -q '\"state\":\"Running\"'"; then
  echo "[bluegreen] 冒烟检查失败，放弃切流（旧版本 $ACTIVE 不受影响）" >&2
  abort_target
  exit 1
fi

echo "[bluegreen] 切换 Service $SERVICE 流量到 $TARGET"
if ! kubectl -n "$NAMESPACE" patch svc "$SERVICE" -p "{\"spec\":{\"selector\":{\"app\":\"${APP_NAME}\",\"color\":\"$TARGET\"}}}"; then
  echo "[bluegreen] 切换 Service 失败，旧版本 $ACTIVE 仍在服务" >&2
  abort_target
  exit 1
fi
ABORT_TARGET=0

if [ "$AUTO_ROLLBACK" = "1" ]; then
  echo "[bluegreen] 缩容旧颜色 $ACTIVE_DEPLOY 到 0（等待 Pod preStop 排空/终止）"
  kubectl -n "$NAMESPACE" scale deployment/"$ACTIVE_DEPLOY" --replicas=0
  deadline=$(( $(date +%s) + ROLLOUT_TIMEOUT ))
  while :; do
    old_pods="$(kubectl -n "$NAMESPACE" get pods -l "app=${APP_NAME},color=$ACTIVE" \
      --field-selector=status.phase=Running -o name 2>/dev/null || true)"
    if [ -z "$old_pods" ]; then break; fi
    if [ "$(date +%s)" -ge "$deadline" ]; then
      echo "[bluegreen] 旧 Pod 仍在终止，请检查 kubectl -n $NAMESPACE get pods -l color=$ACTIVE" >&2
      break
    fi
    sleep 2
  done
else
  echo "[bluegreen] 已跳过旧颜色缩容（AUTO_ROLLBACK=0），请手动 kubectl -n $NAMESPACE scale deployment/$ACTIVE_DEPLOY --replicas=0"
fi

echo "[bluegreen] 完成 active=$TARGET"
echo "[bluegreen] 回滚命令：$0 --rollback"
