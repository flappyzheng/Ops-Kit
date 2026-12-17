#!/usr/bin/env bash
# 本地一条命令冒烟：publish 示例服务 → 临时端口启动 → 校验 /healthCheck、/ready、/version、/metrics
# → 调 /internal/drain 验证优雅退出 → 清理临时目录与进程。
# 用法：deploy/scripts/local-smoke.sh
# 可选环境变量：
#   APP_PROJECT=samples/MinimalServer/MinimalServer.csproj   要 publish 的项目
#   APP_DLL=MinimalServer.dll                                入口 dll
#   SMOKE_HTTP_PORT=3300                                     临时 HTTP 端口
#   SMOKE_DRAIN_TIMEOUT=2                                    排空超时秒数
#   KEEP_SMOKE_DIR=1                                         保留临时目录便于排查
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$REPO_ROOT"

if [ -z "${DOTNET_BIN:-}" ]; then
  if [ -x "$HOME/AppData/Local/Microsoft/dotnet/dotnet.exe" ]; then
    DOTNET_BIN="$HOME/AppData/Local/Microsoft/dotnet/dotnet.exe"
  elif command -v dotnet >/dev/null 2>&1; then
    DOTNET_BIN="dotnet"
  else
    echo "[smoke] 缺少 dotnet，请安装 .NET 10 SDK 或设置 DOTNET_BIN" >&2
    exit 1
  fi
fi

APP_PROJECT="${APP_PROJECT:-samples/MinimalServer/MinimalServer.csproj}"
APP_DLL="${APP_DLL:-MinimalServer.dll}"
SMOKE_HTTP_PORT="${SMOKE_HTTP_PORT:-3300}"
SMOKE_DRAIN_TIMEOUT="${SMOKE_DRAIN_TIMEOUT:-2}"
KEEP_SMOKE_DIR="${KEEP_SMOKE_DIR:-0}"

TMP_ROOT="$(mktemp -d "${TMPDIR:-/tmp}/opskit-smoke-XXXXXX")"
APP_DIR="$TMP_ROOT/app"
LOG="$TMP_ROOT/server.log"
SERVER_PID=""

cleanup() {
  local code=$?
  if [ -n "$SERVER_PID" ] && kill -0 "$SERVER_PID" 2>/dev/null; then
    kill "$SERVER_PID" 2>/dev/null || true
    for _ in $(seq 1 20); do
      kill -0 "$SERVER_PID" 2>/dev/null || break
      sleep 0.1
    done
    if kill -0 "$SERVER_PID" 2>/dev/null; then
      kill -9 "$SERVER_PID" 2>/dev/null || true
    fi
  fi
  if [ "$KEEP_SMOKE_DIR" = "1" ]; then
    echo "[smoke] 保留临时目录：$TMP_ROOT"
  else
    rm -rf "$TMP_ROOT"
  fi
  exit "$code"
}
trap cleanup EXIT INT TERM

echo "[smoke] dotnet publish $APP_PROJECT -> $APP_DIR"
"$DOTNET_BIN" publish "$APP_PROJECT" -c Release -o "$APP_DIR" -v q

echo "[smoke] 启动临时实例 http=$SMOKE_HTTP_PORT"
cd "$APP_DIR"
OPS_MODE=local \
OPS_VERSION=smoke \
OPS_DRAIN_TIMEOUT_SECONDS="$SMOKE_DRAIN_TIMEOUT" \
ASPNETCORE_URLS="http://127.0.0.1:${SMOKE_HTTP_PORT}" \
"$DOTNET_BIN" "$APP_DLL" > "$LOG" 2>&1 &
SERVER_PID=$!
cd "$REPO_ROOT"

check_url() {
  local name="$1" url="$2"
  local body_file="$TMP_ROOT/${name}.out"
  local code
  code="$(curl -sS -o "$body_file" -w "%{http_code}" "$url" || true)"
  if [ "$code" != "200" ]; then
    echo "[smoke] $name 失败 HTTP $code url=$url" >&2
    echo "[smoke] 服务端日志尾部：" >&2
    tail -n 40 "$LOG" >&2 || true
    exit 1
  fi
  echo "[smoke] $name HTTP 200"
  cat "$body_file"
  echo
}

echo "[smoke] 等待服务启动..."
STARTED=0
for _ in $(seq 1 60); do
  if ! kill -0 "$SERVER_PID" 2>/dev/null; then
    echo "[smoke] 服务进程提前退出，日志：" >&2
    tail -n 80 "$LOG" >&2 || true
    exit 1
  fi
  if curl -fsS "http://127.0.0.1:${SMOKE_HTTP_PORT}/healthCheck" >/dev/null 2>&1; then
    STARTED=1
    break
  fi
  sleep 0.5
done

if [ "$STARTED" != "1" ]; then
  echo "[smoke] 启动超时，日志：" >&2
  tail -n 80 "$LOG" >&2 || true
  exit 1
fi

check_url healthCheck "http://127.0.0.1:${SMOKE_HTTP_PORT}/healthCheck"
check_url ready "http://127.0.0.1:${SMOKE_HTTP_PORT}/ready"
check_url version "http://127.0.0.1:${SMOKE_HTTP_PORT}/version"

if ! grep -q '"state":"Running"' "$TMP_ROOT/version.out"; then
  echo "[smoke] /version 状态不是 Running" >&2
  exit 1
fi

check_url metrics "http://127.0.0.1:${SMOKE_HTTP_PORT}/metrics"
if ! grep -q '^opskit_server_ready 1' "$TMP_ROOT/metrics.out"; then
  echo "[smoke] /metrics 缺少 opskit_server_ready 1" >&2
  exit 1
fi

echo "[smoke] 触发排空 /internal/drain?timeoutSec=${SMOKE_DRAIN_TIMEOUT}"
DRAIN_CODE="$(curl -sS -o "$TMP_ROOT/drain.out" -w "%{http_code}" -X POST \
  "http://127.0.0.1:${SMOKE_HTTP_PORT}/internal/drain?timeoutSec=${SMOKE_DRAIN_TIMEOUT}" || true)"
cat "$TMP_ROOT/drain.out"
echo
if [ "$DRAIN_CODE" != "200" ]; then
  echo "[smoke] drain 失败 HTTP $DRAIN_CODE" >&2
  exit 1
fi

echo "[smoke] 等待进程优雅退出..."
EXITED=0
for _ in $(seq 1 60); do
  if ! kill -0 "$SERVER_PID" 2>/dev/null; then
    EXITED=1
    break
  fi
  sleep 0.5
done

if [ "$EXITED" != "1" ]; then
  echo "[smoke] 进程未在超时内退出，日志：" >&2
  tail -n 80 "$LOG" >&2 || true
  exit 1
fi

echo "[smoke] 优雅退出成功，本地冒烟全部通过"
