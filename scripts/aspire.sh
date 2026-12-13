#!/usr/bin/env bash
set -euo pipefail

cd -P "$(dirname "$0")/.."
source scripts/local-runtime.sh

require_dotnet
dotnet tool restore
port="${RELEASE_HUB_PG_PORT:-55490}"
[[ "$port" =~ ^[0-9]{1,5}$ ]] && ((10#$port >= 1024 && 10#$port <= 65535)) || {
    echo 'Set RELEASE_HUB_PG_PORT to an integer from 1024 to 65535.' >&2; exit 1
}
trap stop_postgres EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

start_demo_databases "$port"
export ReleaseHub__UseLocalPostgres=true
dotnet aspire run --non-interactive
