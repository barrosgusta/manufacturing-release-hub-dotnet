#!/usr/bin/env bash
set -euo pipefail

cd -P "$(dirname "$0")/.."
source scripts/local-runtime.sh

require_dotnet
port="${RELEASE_HUB_TEST_PG_PORT:-55489}"
[[ "$port" =~ ^[0-9]{1,5}$ ]] && ((10#$port >= 1024 && 10#$port <= 65535)) || {
    echo 'Set RELEASE_HUB_TEST_PG_PORT to an integer from 1024 to 65535.' >&2; exit 1;
}
trap stop_postgres EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

start_postgres "$port"
export RELEASE_HUB_TEST_POSTGRES="$PG_CONNECTION;Database=postgres"
dotnet test "$@"
