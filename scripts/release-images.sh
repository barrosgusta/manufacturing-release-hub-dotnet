#!/usr/bin/env bash
set -euo pipefail

fail() { echo "$1" >&2; exit 1; }
bundle=${RELEASE_HUB_BUNDLE:?Set RELEASE_HUB_BUNDLE to the candidate directory}
commit=${GITHUB_SHA:-$(git rev-parse HEAD)}
[[ "$commit" =~ ^[0-9a-f]{40}$ ]] || fail "Expected a full commit SHA."
archive="$bundle/images.tar"
manifest="$bundle/manifest.json"
services=(portal worker mock-erp)

checksum() { sha256sum < "$archive" | cut -d ' ' -f1; }

pack() {
    [[ $# == 3 ]] || fail "Expected the portal, worker and mock ERP image IDs."
    for id in "$@"; do
        [[ "$id" =~ ^sha256:[0-9a-f]{64}$ ]] || fail "Invalid image ID."
    done
    mkdir "$bundle"
    docker image save --output "$archive" "$@"
    local hash
    hash=$(checksum)
    jq -n --arg commit "$commit" --arg hash "$hash" --arg portal "$1" --arg worker "$2" --arg erp "$3" \
        '{commit: $commit, sha256: $hash, images: {portal: $portal, worker: $worker, "mock-erp": $erp}}' > "$manifest"
}

validate() {
    jq -se --arg commit "$commit" '
        length == 1 and (.[0] |
        .commit == $commit and (.sha256 | test("^[a-f0-9]{64}$")) and
        (.images | keys == ["mock-erp","portal","worker"]) and
        ([.images[]] | unique | length == 3) and
        all(.images[]; test("^sha256:[a-f0-9]{64}$")))' "$manifest" >/dev/null || fail "Unexpected candidate manifest."
    local hash
    hash=$(checksum)
    [[ "$(jq -r .sha256 "$manifest")" == "$hash" ]] || fail "Image archive checksum mismatch."
}

image_id() { jq -er --arg name "$1" '.images[$name]' "$manifest"; }

restore() {
    validate
    docker image load --input "$archive"
    for service in "${services[@]}"; do
        id=$(image_id "$service")
        [[ "$(docker image inspect --format '{{.Id}}' "$id")" == "$id" ]] || fail "Missing tested image for $service."
    done
}

publish() {
    [[ "${GITHUB_ACTIONS:-}" == true && "${GITHUB_EVENT_NAME:-}" == workflow_dispatch &&
       "${GITHUB_REPOSITORY_ID:-}" == 1501464936 && "${GITHUB_REF:-}" == refs/heads/main ]] ||
        fail "Publishing requires a manual run on the Release Hub main branch."
    [[ "${ACR_NAME:-}" =~ ^acrmrh[a-z0-9]{5,12}$ ]] || fail "Invalid sandbox registry."
    [[ ! -e "$bundle/release.json" ]] || fail "Expected a fresh candidate directory."
    validate
    local registry="$ACR_NAME.azurecr.io" service ref result digest
    local digests=()
    trap 'docker logout "$ACR_NAME.azurecr.io" >/dev/null || true' EXIT
    az acr login --name "$ACR_NAME"
    for service in "${services[@]}"; do
        ref="$registry/$service:$commit"
        docker image tag "$(image_id "$service")" "$ref"
        result=$(docker image push "$ref")
        # The registry digest identifies a manifest. A local image ID cannot replace it.
        digest=$(awk '$2 == "digest:" {print $3}' <<< "$result")
        [[ "$digest" =~ ^sha256:[0-9a-f]{64}$ ]] || fail "Missing registry digest for $service."
        digests+=("$digest")
    done
    jq -n --arg commit "$commit" --arg registry "$registry" --arg portal "${digests[0]}" \
        --arg worker "${digests[1]}" --arg erp "${digests[2]}" \
        '{commit: $commit, registry: $registry, migration_digest: $portal,
          portal_digest: $portal, worker_digest: $worker, mock_erp_digest: $erp}' > "$bundle/release.json"
}

case "${1:-}" in
    pack) shift; pack "$@" ;;
    restore) restore ;;
    publish) publish ;;
    *) fail "Expected pack, restore or publish." ;;
esac
