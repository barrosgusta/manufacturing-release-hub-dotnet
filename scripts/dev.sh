#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "$0")/.."
source scripts/local-runtime.sh

require_dotnet
command -v curl >/dev/null
web_port="${RELEASE_HUB_WEB_PORT:-5188}"
erp_port="${RELEASE_HUB_ERP_PORT:-5189}"
pg_port="${RELEASE_HUB_PG_PORT:-55488}"
for port in "$web_port" "$erp_port" "$pg_port"; do
    [[ "$port" =~ ^[0-9]{1,5}$ ]] && ((10#$port >= 1024 && 10#$port <= 65535)) || {
        echo 'Set demo ports to integers from 1024 to 65535.' >&2; exit 1;
    }
done
if [[ "$web_port" == "$erp_port" || "$pg_port" == "$web_port" || "$pg_port" == "$erp_port" ]]; then
    echo 'Use distinct ports for the web app, ERP and PostgreSQL.' >&2
    exit 1
fi

children=()
cleanup() {
    for pid in "${children[@]+"${children[@]}"}"; do kill "$pid" 2>/dev/null || true; done
    for pid in "${children[@]+"${children[@]}"}"; do wait "$pid" 2>/dev/null || true; done
    stop_postgres
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

dotnet build
start_postgres "$pg_port"
for database in release_hub mock_erp; do
    "$PG_BIN/createdb" -h "$PG_WORKSPACE" -p "$pg_port" -U release_demo "$database"
done

export DOTNET_ENVIRONMENT=Development ASPNETCORE_ENVIRONMENT=Development
export ConnectionStrings__hubdb="$PG_CONNECTION;Database=release_hub"
export ConnectionStrings__erpdb="$PG_CONNECTION;Database=mock_erp"
export Erp__Url="http://127.0.0.1:$erp_port/"
export Erp__FailFirstAck=true
export Logging__LogLevel__Microsoft=Warning

launch() {
    local project="$1"
    shift
    dotnet "src/$project/bin/Debug/net11.0/$project.dll" "$@" > "$PG_WORKSPACE/$project.log" 2>&1 &
    children+=("$!")
}

wait_for_health() {
    local url="$1" pid="$2" log="$3"
    for ((retry=0; retry<100; retry++)); do
        kill -0 "$pid" 2>/dev/null || { cat "$log" >&2; return 1; }
        if curl -fsS --max-time 1 "$url/health" >/dev/null 2>&1; then
            return
        fi
        sleep .2
    done
    cat "$log" >&2
    return 1
}

launch ReleaseHub.MockErp --urls "http://127.0.0.1:$erp_port"
wait_for_health "http://127.0.0.1:$erp_port" "${children[0]}" "$PG_WORKSPACE/ReleaseHub.MockErp.log"
launch ReleaseHub.Web --urls "http://127.0.0.1:$web_port" --contentRoot "$PWD/src/ReleaseHub.Web"
wait_for_health "http://127.0.0.1:$web_port" "${children[1]}" "$PG_WORKSPACE/ReleaseHub.Web.log"
launch ReleaseHub.Worker

printf '\nManufacturing Release Hub  http://127.0.0.1:%s/\n' "$web_port"
printf 'Mock ERP health            http://127.0.0.1:%s/health\n' "$erp_port"
printf 'Local logs                 %s\n\n' "$PG_WORKSPACE"
printf '%s\n' 'Load sample, preview changes, then approve and publish. Press Ctrl+C to stop.'

while true; do
    for pid in "${children[@]}"; do
        if ! kill -0 "$pid" 2>/dev/null; then
            for log in "$PG_WORKSPACE"/ReleaseHub.*.log; do
                printf '\n%s\n' "$log" >&2
                tail -n 30 "$log" >&2
            done
            exit 1
        fi
    done
    sleep 1
done
