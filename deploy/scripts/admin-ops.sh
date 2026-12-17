#!/usr/bin/env bash
# OpsKit 运维/管理端命令行助手：查健康、看生命周期状态、看指标、排空/停机、调自定义接口、看审计。
# 用法：
#   deploy/scripts/admin-ops.sh health
#   deploy/scripts/admin-ops.sh version
#   deploy/scripts/admin-ops.sh status
#   deploy/scripts/admin-ops.sh overview
#   deploy/scripts/admin-ops.sh metrics
#   deploy/scripts/admin-ops.sh routes
#   deploy/scripts/admin-ops.sh audit [limit]
#   deploy/scripts/admin-ops.sh drain [timeoutSec] [reason]
#   deploy/scripts/admin-ops.sh shutdown [timeoutSec] [reason]
#   deploy/scripts/admin-ops.sh call GET <apiPath>
#   deploy/scripts/admin-ops.sh call POST <apiPath> ['{"json":"body"}']
# 环境变量：
#   HTTP_BASE=http://127.0.0.1:3000     业务/健康检查/指标地址
#   ADMIN_BASE=$HTTP_BASE               管理端地址（默认与管理接口同端口；独立端口时覆盖）
#   ADMIN_PATH=/admin                   管理端前缀
#   ADMIN_USER=admin                    管理端 Basic Auth 用户名
#   ADMIN_PASSWORD=admin123             管理端 Basic Auth 密码（生产请显式传入）
set -euo pipefail

HTTP_BASE="${HTTP_BASE:-http://127.0.0.1:${HTTP_PORT:-3000}}"
ADMIN_BASE="${ADMIN_BASE:-$HTTP_BASE}"
ADMIN_PATH="${ADMIN_PATH:-/admin}"
ADMIN_USER="${ADMIN_USER:-admin}"
ADMIN_PASSWORD="${ADMIN_PASSWORD:-admin123}"

usage() {
  sed -n '2,17p' "$0" | sed 's/^# \{0,1\}//'
}

if [ $# -lt 1 ]; then
  usage
  exit 2
fi

CMD="$1"
shift

admin_curl() {
  curl -fsS -u "${ADMIN_USER}:${ADMIN_PASSWORD}" "$@"
}

http_code() {
  curl -sS -o /dev/null -w "%{http_code}" "$1" || true
}

case "$CMD" in
  health)
    echo "GET  ${HTTP_BASE}/healthCheck -> HTTP $(http_code "${HTTP_BASE}/healthCheck")"
    echo "GET  ${HTTP_BASE}/ready       -> HTTP $(http_code "${HTTP_BASE}/ready")"
    echo "GET  ${HTTP_BASE}/version     ->"
    curl -fsS "${HTTP_BASE}/version" || true
    echo
    ;;
  version)
    curl -fsS "${HTTP_BASE}/version"
    echo
    ;;
  metrics)
    curl -fsS "${HTTP_BASE}/metrics"
    ;;
  status)
    admin_curl "${ADMIN_BASE}${ADMIN_PATH}/api/lifecycle/status"
    echo
    ;;
  overview)
    admin_curl "${ADMIN_BASE}${ADMIN_PATH}/api/overview"
    echo
    ;;
  routes)
    admin_curl "${ADMIN_BASE}${ADMIN_PATH}/api/routes"
    echo
    ;;
  audit)
    LIMIT="${1:-20}"
    admin_curl "${ADMIN_BASE}${ADMIN_PATH}/api/audit?limit=${LIMIT}"
    echo
    ;;
  drain)
    TIMEOUT="${1:-120}"
    REASON="${2:-admin-drain}"
    admin_curl -X POST -G \
      --data-urlencode "timeoutSec=${TIMEOUT}" \
      --data-urlencode "reason=${REASON}" \
      "${ADMIN_BASE}${ADMIN_PATH}/api/lifecycle/drain"
    echo
    ;;
  shutdown)
    TIMEOUT="${1:-0}"
    REASON="${2:-admin-shutdown}"
    admin_curl -X POST -G \
      --data-urlencode "timeoutSec=${TIMEOUT}" \
      --data-urlencode "reason=${REASON}" \
      "${ADMIN_BASE}${ADMIN_PATH}/api/lifecycle/shutdown"
    echo
    ;;
  call)
    METHOD="${1:-}"
    API_PATH="${2:-}"
    BODY="${3:-}"
    if [ -z "$METHOD" ] || [ -z "$API_PATH" ]; then
      echo "用法：$0 call <GET|POST> <apiPath> [jsonBody]" >&2
      exit 2
    fi
    API_PATH="${API_PATH#/}"
    if [ "$(printf '%s' "$METHOD" | tr '[:lower:]' '[:upper:]')" = "POST" ]; then
      admin_curl -X POST -H "Content-Type: application/json" -d "${BODY:-{\}}" \
        "${ADMIN_BASE}${ADMIN_PATH}/api/${API_PATH}"
    else
      admin_curl "${ADMIN_BASE}${ADMIN_PATH}/api/${API_PATH}"
    fi
    echo
    ;;
  -h|--help|help)
    usage
    ;;
  *)
    echo "未知命令：$CMD" >&2
    usage >&2
    exit 2
    ;;
esac
