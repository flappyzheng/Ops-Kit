#!/usr/bin/env bash
# 滚动发布脚本：迁移 Job（可选）→ 更新镜像 → 等待 rollout（新 Pod /ready 通过）→ 容器内冒烟 /ready、/healthCheck、/version。
# 用法：deploy/scripts/rolling-release.sh <image:tag>
# 可选环境变量：
#   NAMESPACE=default DEPLOYMENT=my-server APP_NAME=$DEPLOYMENT CONTAINER=server HTTP_PORT=3000
#   ROLLOUT_TIMEOUT=300 MIGRATION_TIMEOUT=180 SKIP_MIGRATION=1 AUTO_ROLLBACK=1
#   JOB_NAME=<APP_NAME>-migration（SKIP_MIGRATION=0 时使用 deploy/k8s/migration-job.yaml 模板）
set -euo pipefail

usage() {
  echo "用法: $0 <image:tag>" >&2
  echo "环境变量: NAMESPACE DEPLOYMENT APP_NAME CONTAINER HTTP_PORT ROLLOUT_TIMEOUT MIGRATION_TIMEOUT SKIP_MIGRATION AUTO_ROLLBACK JOB_NAME" >&2
}

IMAGE="${1:-${IMAGE:-}}"
if [ -z "$IMAGE" ]; then
  usage
  exit 2
fi

NAMESPACE="${NAMESPACE:-default}"
DEPLOYMENT="${DEPLOYMENT:-my-server}"
APP_NAME="${APP_NAME:-$DEPLOYMENT}"
CONTAINER="${CONTAINER:-server}"
ROLLOUT_TIMEOUT="${ROLLOUT_TIMEOUT:-300}"
MIGRATION_TIMEOUT="${MIGRATION_TIMEOUT:-180}"
AUTO_ROLLBACK="${AUTO_ROLLBACK:-1}"
SKIP_MIGRATION="${SKIP_MIGRATION:-1}"
JOB_NAME="${JOB_NAME:-${APP_NAME}-migration}"
HTTP_PORT="${HTTP_PORT:-3000}"
REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"

command -v kubectl >/dev/null 2>&1 || { echo "缺少 kubectl" >&2; exit 1; }

PREV_IMAGE="$(kubectl -n "$NAMESPACE" get deployment "$DEPLOYMENT" \
  -o jsonpath="{.spec.template.spec.containers[?(@.name=='$CONTAINER')].image}" 2>/dev/null || true)"
echo "[release] namespace=$NAMESPACE deployment=$DEPLOYMENT image=$IMAGE prev=${PREV_IMAGE:-<none>}"

if [ "$SKIP_MIGRATION" != "1" ]; then
  echo "[release] 执行迁移 Job $JOB_NAME"
  kubectl -n "$NAMESPACE" delete job "$JOB_NAME" --ignore-not-found >/dev/null
  sed "s|REPLACE_WITH_IMAGE|$IMAGE|g; s|name: my-server-migration|name: $JOB_NAME|g" \
    "$REPO_ROOT/deploy/k8s/migration-job.yaml" | kubectl -n "$NAMESPACE" apply -f -
  kubectl -n "$NAMESPACE" wait --for=condition=complete "job/$JOB_NAME" --timeout="${MIGRATION_TIMEOUT}s"
fi

rollback() {
  if [ "$AUTO_ROLLBACK" = "1" ] && [ -n "$PREV_IMAGE" ]; then
    echo "[release] 发布失败，自动回滚到 $PREV_IMAGE" >&2
    kubectl -n "$NAMESPACE" set image deployment/"$DEPLOYMENT" "$CONTAINER"="$PREV_IMAGE" || true
    kubectl -n "$NAMESPACE" rollout status deployment/"$DEPLOYMENT" --timeout="${ROLLOUT_TIMEOUT}s" || true
  else
    echo "[release] 发布失败；手动回滚：kubectl -n $NAMESPACE rollout undo deployment/$DEPLOYMENT" >&2
  fi
}

echo "[release] 更新镜像并等待滚动完成"
kubectl -n "$NAMESPACE" set image deployment/"$DEPLOYMENT" "$CONTAINER"="$IMAGE"
if ! kubectl -n "$NAMESPACE" rollout status deployment/"$DEPLOYMENT" --timeout="${ROLLOUT_TIMEOUT}s"; then
  rollback
  exit 1
fi

echo "[release] 容器内冒烟检查"
if ! kubectl -n "$NAMESPACE" exec deployment/"$DEPLOYMENT" -c "$CONTAINER" -- \
  sh -c "curl -fsS http://127.0.0.1:${HTTP_PORT}/ready >/dev/null && curl -fsS http://127.0.0.1:${HTTP_PORT}/healthCheck >/dev/null && curl -fsS http://127.0.0.1:${HTTP_PORT}/version | grep -q '\"state\":\"Running\"'"; then
  echo "[release] 冒烟检查失败" >&2
  rollback
  exit 1
fi

echo "[release] 发布成功 image=$IMAGE"
echo "[release] 回滚命令：kubectl -n $NAMESPACE rollout undo deployment/$DEPLOYMENT"
