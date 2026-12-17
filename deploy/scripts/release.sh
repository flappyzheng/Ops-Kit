#!/usr/bin/env bash
# 一条命令发布（K8s）：可选构建并推送镜像 → 调 rolling-release.sh 或 bluegreen-release.sh。
# 用法：
#   deploy/scripts/release.sh <image:tag>              发布已推送的镜像
#   BUILD_IMAGE=1 deploy/scripts/release.sh            构建当前提交镜像后发布
#   RELEASE_MODE=bluegreen deploy/scripts/release.sh    蓝绿发布
#   deploy/scripts/release.sh --rollback                蓝绿回滚（切回非活跃颜色）
# 环境变量：
#   RELEASE_MODE=rolling|bluegreen|canary     默认 rolling
#   BUILD_IMAGE=0|1                    默认 0；1 时按 Dockerfile 构建并 push
#   DOCKERFILE=deploy/docker/Dockerfile.template
#   APP_PROJECT=samples/MinimalServer/MinimalServer.csproj  APP_DLL=MinimalServer.dll
#   REGISTRY=registry.example.com/team  APP_NAME=my-server
#   IMAGE=<image:tag>                  外部指定镜像（优先于 REGISTRY/APP_NAME 推导）
#   SKIP_VERIFY=1                      跳过本地测试（CI 已跑过时）
#   NAMESPACE / DEPLOYMENT / SERVICE / CONTAINER / HTTP_PORT / ROLLOUT_TIMEOUT / SKIP_MIGRATION / AUTO_ROLLBACK
#   CANARY_STEPS / CANARY_PAUSE_SECONDS / AUTO_PROMOTE / TOTAL_REPLICAS
#   会原样透传给 rolling-release.sh / bluegreen-release.sh / canary-release.sh。
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$REPO_ROOT"

RELEASE_MODE="${RELEASE_MODE:-rolling}"
BUILD_IMAGE="${BUILD_IMAGE:-0}"
DOCKERFILE="${DOCKERFILE:-deploy/docker/Dockerfile.template}"
APP_PROJECT="${APP_PROJECT:-samples/MinimalServer/MinimalServer.csproj}"
APP_DLL="${APP_DLL:-MinimalServer.dll}"
APP_NAME="${APP_NAME:-my-server}"
REGISTRY="${REGISTRY:-}"

# --rollback / --promote 只对蓝绿/灰度有意义，直接转发
if [ "${1:-}" = "--rollback" ]; then
  if [ "$RELEASE_MODE" = "canary" ]; then
    APP_NAME="$APP_NAME" exec bash "$REPO_ROOT/deploy/scripts/canary-release.sh" --rollback
  else
    APP_NAME="$APP_NAME" exec bash "$REPO_ROOT/deploy/scripts/bluegreen-release.sh" --rollback
  fi
fi
if [ "${1:-}" = "--promote" ] && [ "$RELEASE_MODE" = "canary" ]; then
  APP_NAME="$APP_NAME" exec bash "$REPO_ROOT/deploy/scripts/canary-release.sh" --promote
fi

IMAGE="${1:-${IMAGE:-}}"
TAG="${IMAGE_TAG:-$(git -C "$REPO_ROOT" rev-parse --short HEAD 2>/dev/null || echo dev)}"

if [ -z "$IMAGE" ]; then
  if [ -z "$REGISTRY" ]; then
    echo "[release] 请传入 <image:tag>、设置 IMAGE 或设置 REGISTRY+APP_NAME" >&2
    exit 2
  fi
  IMAGE="${REGISTRY}/${APP_NAME}:${TAG}"
fi

if [ "${SKIP_VERIFY:-0}" != "1" ]; then
  echo "[release] 本地校验"
  DOTNET_BIN="${DOTNET_BIN:-$( [ -x "$HOME/AppData/Local/Microsoft/dotnet/dotnet.exe" ] && echo "$HOME/AppData/Local/Microsoft/dotnet/dotnet.exe" || echo dotnet )}"
  "$DOTNET_BIN" run --project tests/OpsKit.Verify/OpsKit.Verify.csproj -c Release --nologo
fi

if [ "$BUILD_IMAGE" = "1" ]; then
  echo "[release] 构建并推送镜像 $IMAGE"
  docker build -f "$DOCKERFILE" \
    --build-arg "APP_PROJECT=${APP_PROJECT}" \
    --build-arg "APP_DLL=${APP_DLL}" \
    --build-arg "GIT_SHA=${TAG}" \
    -t "$IMAGE" .
  docker push "$IMAGE"
fi

if [ "$RELEASE_MODE" = "bluegreen" ]; then
  APP_NAME="$APP_NAME" exec bash "$REPO_ROOT/deploy/scripts/bluegreen-release.sh" "$IMAGE"
elif [ "$RELEASE_MODE" = "canary" ]; then
  APP_NAME="$APP_NAME" exec bash "$REPO_ROOT/deploy/scripts/canary-release.sh" "$IMAGE"
else
  APP_NAME="$APP_NAME" exec bash "$REPO_ROOT/deploy/scripts/rolling-release.sh" "$IMAGE"
fi
