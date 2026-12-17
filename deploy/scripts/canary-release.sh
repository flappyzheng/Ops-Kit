#!/usr/bin/env bash
# 灰度发布脚本（按副本比例切流：stable + canary 由同一个 Service 选中，canary 副本占比 ≈ 灰度比例）。
# 用法：
#   deploy/scripts/canary-release.sh <image:tag>   按 CANARY_STEPS 逐步放大灰度，结束后按 AUTO_PROMOTE 转正或保留
#   deploy/scripts/canary-release.sh --promote     把当前 canary 镜像转正到 stable，并缩容 canary
#   deploy/scripts/canary-release.sh --rollback    回滚灰度：缩容 canary 到 0（stable 不受影响）
# 前置：按 deploy/k8s/canary/ 部署 <APP_NAME>-stable（运行）/ <APP_NAME>-canary（0 副本）/ <APP_NAME> Service（只选 app）。
# 可选环境变量：
#   NAMESPACE=default APP_NAME=my-server SERVICE=$APP_NAME CONTAINER=server HTTP_PORT=3000
#   TOTAL_REPLICAS=<stable 初始副本数，为空则读取 stable 当前副本数，再默认 4>
#   CANARY_STEPS=25,50,75  CANARY_PAUSE_SECONDS=30  AUTO_PROMOTE=1
#   ROLLOUT_TIMEOUT=300  MIGRATION_TIMEOUT=180  SKIP_MIGRATION=1  JOB_NAME=<APP_NAME>-migration
set -euo pipefail

usage() {
  echo "用法: $0 <image:tag> | --promote | --rollback" >&2
  echo "环境变量: NAMESPACE APP_NAME SERVICE CONTAINER HTTP_PORT TOTAL_REPLICAS CANARY_STEPS CANARY_PAUSE_SECONDS AUTO_PROMOTE ROLLOUT_TIMEOUT SKIP_MIGRATION JOB_NAME" >&2
}

MODE="release"
case "${1:-}" in
  --promote) MODE="promote"; shift ;;
  --rollback) MODE="rollback"; shift ;;
esac
IMAGE="${1:-${IMAGE:-}}"
if [ "$MODE" = "release" ] && [ -z "$IMAGE" ]; then
  usage
  exit 2
fi

NAMESPACE="${NAMESPACE:-default}"
APP_NAME="${APP_NAME:-my-server}"
SERVICE="${SERVICE:-$APP_NAME}"
CONTAINER="${CONTAINER:-server}"
HTTP_PORT="${HTTP_PORT:-3000}"
CANARY_STEPS="${CANARY_STEPS:-25,50,75}"
CANARY_PAUSE_SECONDS="${CANARY_PAUSE_SECONDS:-30}"
AUTO_PROMOTE="${AUTO_PROMOTE:-1}"
ROLLOUT_TIMEOUT="${ROLLOUT_TIMEOUT:-300}"
MIGRATION_TIMEOUT="${MIGRATION_TIMEOUT:-180}"
SKIP_MIGRATION="${SKIP_MIGRATION:-1}"
JOB_NAME="${JOB_NAME:-${APP_NAME}-migration}"
REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"

STABLE_DEPLOY="${APP_NAME}-stable"
CANARY_DEPLOY="${APP_NAME}-canary"

command -v kubectl >/dev/null 2>&1 || { echo "缺少 kubectl" >&2; exit 1; }

scale_deploy() {
  kubectl -n "$NAMESPACE" scale deployment/"$1" --replicas="$2" >/dev/null
}

canary_image() {
  kubectl -n "$NAMESPACE" get deployment "$CANARY_DEPLOY" \
    -o jsonpath="{.spec.template.spec.containers[?(@.name=='$CONTAINER')].image}" 2>/dev/null || true
}

smoke_canary() {
  kubectl -n "$NAMESPACE" exec deployment/"$CANARY_DEPLOY" -c "$CONTAINER" -- \
    sh -c "curl -fsS http://127.0.0.1:${HTTP_PORT}/ready >/dev/null && curl -fsS http://127.0.0.1:${HTTP_PORT}/healthCheck >/dev/null && curl -fsS http://127.0.0.1:${HTTP_PORT}/version | grep -q '\"state\":\"Running\"'"
}

promote() {
  local image
  image="$(canary_image)"
  if [ -z "$image" ]; then
    echo "[canary] 读取 $CANARY_DEPLOY 镜像失败，无法转正" >&2
    exit 1
  fi
  echo "[canary] 转正：stable 更新到 $image"
  kubectl -n "$NAMESPACE" set image deployment/"$STABLE_DEPLOY" "$CONTAINER"="$image"
  kubectl -n "$NAMESPACE" rollout status deployment/"$STABLE_DEPLOY" --timeout="${ROLLOUT_TIMEOUT}s"
  echo "[canary] 缩容 $CANARY_DEPLOY 到 0"
  scale_deploy "$CANARY_DEPLOY" 0
  echo "[canary] 转正完成 image=$image"
}

if [ "$MODE" = "rollback" ]; then
  echo "[canary] 回滚灰度：缩容 $CANARY_DEPLOY 到 0（stable 不受影响）"
  scale_deploy "$CANARY_DEPLOY" 0
  echo "[canary] 完成。stable 当前镜像：$(kubectl -n "$NAMESPACE" get deployment "$STABLE_DEPLOY" -o jsonpath="{.spec.template.spec.containers[?(@.name=='$CONTAINER')].image}" 2>/dev/null || true)"
  exit 0
fi

if [ "$MODE" = "promote" ]; then
  promote
  exit 0
fi

if [ -z "${TOTAL_REPLICAS:-}" ]; then
  TOTAL_REPLICAS="$(kubectl -n "$NAMESPACE" get deployment "$STABLE_DEPLOY" -o jsonpath='{.spec.replicas}' 2>/dev/null || true)"
  if [ -z "$TOTAL_REPLICAS" ] || [ "$TOTAL_REPLICAS" -lt 1 ] 2>/dev/null; then TOTAL_REPLICAS=4; fi
fi
if [ "$TOTAL_REPLICAS" -lt 2 ]; then
  echo "[canary] TOTAL_REPLICAS=$TOTAL_REPLICAS 太小，至少需要 2 个副本才能按比例灰度" >&2
  exit 1
fi

echo "[canary] namespace=$NAMESPACE app=$APP_NAME totalReplicas=$TOTAL_REPLICAS steps=$CANARY_STEPS image=$IMAGE"

# 先确保 canary 处于 0 副本再换镜像，避免旧灰度 Pod 干扰判断
scale_deploy "$CANARY_DEPLOY" 0

if [ "$SKIP_MIGRATION" != "1" ]; then
  echo "[canary] 执行迁移 Job $JOB_NAME"
  kubectl -n "$NAMESPACE" delete job "$JOB_NAME" --ignore-not-found >/dev/null
  sed "s|REPLACE_WITH_IMAGE|$IMAGE|g; s|name: my-server-migration|name: $JOB_NAME|g" \
    "$REPO_ROOT/deploy/k8s/migration-job.yaml" | kubectl -n "$NAMESPACE" apply -f -
  kubectl -n "$NAMESPACE" wait --for=condition=complete "job/$JOB_NAME" --timeout="${MIGRATION_TIMEOUT}s"
fi

kubectl -n "$NAMESPACE" set image deployment/"$CANARY_DEPLOY" "$CONTAINER"="$IMAGE"

rollback_canary() {
  echo "[canary] $1：回滚灰度（缩容 $CANARY_DEPLOY 到 0，恢复 $STABLE_DEPLOY 到 $TOTAL_REPLICAS 副本）" >&2
  scale_deploy "$CANARY_DEPLOY" 0 || true
  scale_deploy "$STABLE_DEPLOY" "$TOTAL_REPLICAS" || true
}

IFS=',' read -r -a STEPS <<< "$CANARY_STEPS"
STEP_INDEX=0
for weight in "${STEPS[@]}"; do
  STEP_INDEX=$((STEP_INDEX + 1))
  weight="${weight//[[:space:]]/}"
  if ! [[ "$weight" =~ ^[0-9]+$ ]] || [ "$weight" -le 0 ] || [ "$weight" -ge 100 ]; then
    echo "[canary] 非法灰度比例 '$weight'（应为 1~99 的整数）" >&2
    rollback_canary "参数错误"
    exit 2
  fi

  canary_n=$(( (TOTAL_REPLICAS * weight + 50) / 100 ))
  if [ "$canary_n" -lt 1 ]; then canary_n=1; fi
  if [ "$canary_n" -ge "$TOTAL_REPLICAS" ]; then canary_n=$((TOTAL_REPLICAS - 1)); fi
  stable_n=$((TOTAL_REPLICAS - canary_n))
  actual=$(( canary_n * 100 / TOTAL_REPLICAS ))

  echo "[canary] 步骤 $STEP_INDEX/${#STEPS[@]}：目标灰度 ${weight}% → canary=${canary_n} stable=${stable_n}（实际约 ${actual}%）"
  scale_deploy "$CANARY_DEPLOY" "$canary_n"
  scale_deploy "$STABLE_DEPLOY" "$stable_n"

  if ! kubectl -n "$NAMESPACE" rollout status deployment/"$CANARY_DEPLOY" --timeout="${ROLLOUT_TIMEOUT}s"; then
    rollback_canary "灰度版本未就绪"
    exit 1
  fi

  if ! smoke_canary; then
    rollback_canary "灰度版本冒烟检查失败"
    exit 1
  fi
  echo "[canary] 灰度 ${weight}% 冒烟通过"

  if [ "$STEP_INDEX" -lt "${#STEPS[@]}" ] && [ "$CANARY_PAUSE_SECONDS" -gt 0 ]; then
    echo "[canary] 观察 ${CANARY_PAUSE_SECONDS}s 后进入下一步..."
    sleep "$CANARY_PAUSE_SECONDS"
  fi
done

if [ "$AUTO_PROMOTE" = "1" ]; then
  promote
  echo "[canary] 发布成功 image=$IMAGE"
else
  echo "[canary] 灰度已停留在最后一步（AUTO_PROMOTE=0）"
  echo "[canary] 转正：$0 --promote    回滚：$0 --rollback"
fi
