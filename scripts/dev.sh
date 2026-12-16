#!/usr/bin/env bash
set -euo pipefail

cd -P "$(dirname "$0")/.."
source scripts/local-runtime.sh

require_dotnet
command -v curl >/dev/null
auth_mode="${Authentication__Mode-Demo}"
case "$auth_mode" in
    Demo) web_host=http://127.0.0.1; web_port="${RELEASE_HUB_WEB_PORT:-5188}" ;;
    Entra) web_host=https://localhost; web_port="${RELEASE_HUB_WEB_PORT:-7188}" ;;
    *) echo 'Use Demo or Entra for Authentication__Mode.' >&2; exit 1 ;;
esac
web_url="$web_host:$web_port"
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

# Keep the native launcher independent of the Aspire CLI and its runtime bundle.
for project in ReleaseHub.MockErp ReleaseHub.Web ReleaseHub.Worker; do
    dotnet build "src/$project"
done
start_demo_databases "$pg_port"

export DOTNET_ENVIRONMENT=Development ASPNETCORE_ENVIRONMENT=Development
export Erp__Url="http://127.0.0.1:$erp_port/"
export Erp__FailFirstAck=true
export Logging__LogLevel__Microsoft=Warning

launch() {
    local slot="$1" project="$2"
    shift 2
    dotnet "src/$project/bin/Debug/net11.0/$project.dll" "$@" >> "$PG_WORKSPACE/$project.log" 2>&1 &
    children[$slot]=$!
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

launch 0 ReleaseHub.MockErp --urls "http://127.0.0.1:$erp_port"
wait_for_health "http://127.0.0.1:$erp_port" "${children[0]}" "$PG_WORKSPACE/ReleaseHub.MockErp.log"
Authentication__Mode="$auth_mode" launch 1 ReleaseHub.Web --urls "$web_url" --contentRoot "$PWD/src/ReleaseHub.Web"
wait_for_health "$web_url" "${children[1]}" "$PG_WORKSPACE/ReleaseHub.Web.log"
launch 2 ReleaseHub.Worker

printf '\nManufacturing Release Hub  %s/ (%s)\n' "$web_url" "$auth_mode"
printf 'Mock ERP health            http://127.0.0.1:%s/health\n' "$erp_port"
printf 'Publishing worker PID      %s\n' "${children[2]}"
printf 'Local logs                 %s\n\n' "$PG_WORKSPACE"
if [[ "$auth_mode" == Demo ]]; then
    printf '%s\n' 'Load sample, preview changes, then approve and publish. Press Ctrl+C to stop.'
else
    printf '%s\n' 'Sign in with a user assigned a Release Hub role. Press Ctrl+C to stop.'
fi

while true; do
    for pid in "${children[0]}" "${children[1]}"; do
        if ! kill -0 "$pid" 2>/dev/null; then
            for log in "$PG_WORKSPACE"/ReleaseHub.*.log; do
                printf '\n%s\n' "$log" >&2
                tail -n 30 "$log" >&2
            done
            exit 1
        fi
    done
    if ! kill -0 "${children[2]}" 2>/dev/null; then
        wait "${children[2]}" || true
        printf 'Publishing worker exited. Restarting it with the same database.\n' >&2
        sleep 1
        launch 2 ReleaseHub.Worker
        printf 'Publishing worker PID      %s\n' "${children[2]}"
    fi
    sleep 1
done
