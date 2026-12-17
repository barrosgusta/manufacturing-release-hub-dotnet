#!/usr/bin/env bash
set -euo pipefail
cd -P "$(dirname "$0")/.."

# Reuse the same local credentials for the lifetime of the Postgres volume.
env_file="${RELEASE_HUB_COMPOSE_ENV:-.env.compose}"
if [[ ! -f "$env_file" ]]; then
    umask 077
    tmp=$(mktemp "$env_file.XXXXXX")
    trap 'rm -f -- "$tmp"' EXIT
    for role in POSTGRES MIGRATOR HUB ERP; do
        password=$(openssl rand -hex 24)
        printf 'RELEASE_%s_PASSWORD=%s\n' "$role" "$password" >> "$tmp"
    done
    ln "$tmp" "$env_file"
    rm -f -- "$tmp"
    trap - EXIT
fi

if (( $# == 0 )); then set -- up --build; fi
exec docker compose --env-file "$env_file" -f compose.yaml "$@"
