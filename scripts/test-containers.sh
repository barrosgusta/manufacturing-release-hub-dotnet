#!/usr/bin/env bash
set -euo pipefail
cd -P "$(dirname "$0")/.."

for tool in docker curl jq openssl; do command -v "$tool" >/dev/null; done
docker compose version
project="releasehub-crash-$(openssl rand -hex 6)"
workspace=$(mktemp -d)
export RELEASE_HUB_COMPOSE_ENV="$workspace/credentials"
export RELEASE_HUB_WEB_PORT=0 RELEASE_HUB_ERP_PORT=0
export Erp__HoldFirstAck=true Erp__RecoveryDemo=false

compose() { ./scripts/compose.sh -p "$project" "$@"; }
cleanup() {
    local result=$?
    trap - EXIT
    if (( result != 0 )); then
        compose ps -a >&2 || true
        compose logs --tail 30 migrate portal worker mock-erp >&2 || true
    fi
    compose down --volumes --rmi local || result=1
    rm -f "$RELEASE_HUB_COMPOSE_ENV"
    rmdir "$workspace"
    exit "$result"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

request() { curl --fail --silent --show-error --max-time 5 "$@"; }
wait_for_json() {
    local url="$1" condition="$2" deadline=$((SECONDS + $3)) body=""
    while (( SECONDS < deadline )); do
        body=$(request "$url") || return 1
        if jq -e "$condition" >/dev/null <<< "$body"; then
            printf '%s\n' "$body"
            return
        fi
        sleep .25
    done
    printf 'Timed out waiting for %s from %s. Last response was %s\n' "$condition" "$url" "$body" >&2
    return 1
}

compose up --build -d --wait --wait-timeout 120
web="http://$(compose port portal 8080)"
erp="http://$(compose port mock-erp 8080)/api/assemblies/FRAME-01"
worker=$(compose ps -q worker)
for service in portal mock-erp worker; do
    [[ "$(compose exec -T "$service" id -u)" =~ ^[1-9][0-9]*$ ]]
done
request --retry 5 --retry-connrefused "$web/_framework/blazor.web.js" -o /dev/null
request "$web/operations" -o /dev/null
# A peer on the Compose network cannot impersonate the host with a Host header.
compose exec -T worker bash -ec '
    exec 3<>/dev/tcp/portal/8080
    printf "GET /api/demo/bom HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n" >&3
    read -r protocol status reason <&3
    [[ "$status" == 401 ]]
'
[[ "$(curl -sS --max-time 5 -o /dev/null -w '%{http_code}' -H 'Origin: https://example.test' "$web/api/demo/bom")" == 401 ]]
compose exec -T postgres psql -X -U postgres -d release_hub -At -v ON_ERROR_STOP=1 <<'SQL' | grep -x t >/dev/null
SELECT NOT has_schema_privilege('hub_runtime', 'public', 'CREATE')
   AND NOT has_table_privilege('hub_runtime', '"__EFMigrationsHistory"', 'INSERT,UPDATE,DELETE')
   AND NOT has_table_privilege('hub_runtime', 'release_events', 'UPDATE,DELETE')
   AND NOT has_database_privilege('hub_runtime', 'mock_erp', 'CONNECT')
   AND NOT has_database_privilege('mock_erp', 'release_hub', 'CONNECT');
SQL
request "$erp/receipts" | jq -e 'length == 0' >/dev/null

id=$(request "$web/api/demo/bom" | request -H 'Content-Type: application/json' -d @- "$web/api/releases" | jq -er '.id')
release="$web/api/releases/$id"
request -X POST "$release/approval" -o /dev/null

# Wait on the committed ERP transaction, never a guessed sleep or a log message.
before=$(wait_for_json "$erp/receipts" 'length == 1' 20)
jq -e --arg id "$id" '.[0].releaseId == $id and .[0].version == 2' >/dev/null <<< "$before"
docker kill --signal KILL "$worker" >/dev/null
[[ "$(docker wait "$worker")" == 137 ]]
request "$release" | jq -e '.status == "Publishing" and [.attempts[].outcome] == ["Started"]' >/dev/null
echo "Killed the worker after ERP commit for $id. The hub still holds the original lease."

compose up -d --no-deps --force-recreate --wait --wait-timeout 30 worker
replacement=$(compose ps -q worker)
[[ -n "$replacement" && "$replacement" != "$worker" ]]
after=$(wait_for_json "$release" '.status == "Published"' 60)
jq -e '.erpVersion == 2 and [.attempts[].outcome] == ["Lease expired", "Published"] and
    [.audit[].action] == ["Imported", "Approved", "Lease expired", "Published"]' >/dev/null <<< "$after"
request "$erp/receipts" | jq -e --argjson original "$before" '. == $original' >/dev/null
request "$erp" | jq -e --argjson plan "$(jq '.plan.lines' <<< "$after")" '
    .version == 2 and .lines == $plan and
    any(.lines[]; .id == "M-01" and .managedByImport == false)' >/dev/null
echo "PASS: replacement worker recovered the expired lease. One unchanged receipt, version 2, approved BOM and manual line intact."

# Export only the images from the containers we just exercised, before teardown.
if [[ -n "${RELEASE_HUB_BUNDLE:-}" ]]; then
    images=()
    for service in portal worker mock-erp; do
        container=$(compose ps -q "$service")
        image=$(docker inspect --format '{{.Image}}' "$container")
        images+=("$image")
    done
    ./scripts/release-images.sh pack "${images[@]}"
fi
