#!/usr/bin/env bash
set -euo pipefail
cd -P "$(dirname "$0")/.."

# Parse YAML so a commented-out lock or a new job permission cannot pass this test.
ruby -ryaml <<'RUBY'
ci, delivery = %w[ci delivery].map { |name| YAML.safe_load(File.read(".github/workflows/#{name}.yml")) }
read = { "contents" => "read" }
abort "CI must stay read-only" unless ci["permissions"] == read &&
  ci.fetch("jobs").values.all? { |job| job.fetch("permissions", read) == read }
events = delivery["on"] || delivery[true] # YAML 1.1 parses the unquoted key as a boolean.
abort "Delivery must be manual" unless events == { "workflow_dispatch" => nil } && delivery["permissions"] == {}
jobs = delivery.fetch("jobs")
candidate, publish = jobs.values_at("candidate", "publish")
abort "Candidate must reuse read-only CI" unless jobs.keys.sort == %w[candidate publish] &&
  candidate["uses"] == "./.github/workflows/ci.yml" && candidate["permissions"] == read
guard = candidate.fetch("if").split(" && ").sort
abort "Only private main may build a candidate" unless guard == [
  "github.repository_id == '1501464936'", "github.event.repository.private == true", "github.ref == 'refs/heads/main'"
].sort
lock = publish.fetch("if")
abort "Publishing must stay locked" unless lock.start_with?("false &&") && !lock.include?("||") &&
  publish["needs"] == "candidate" && !publish.key?("environment") &&
  publish["permissions"] == read.merge("id-token" => "write")
RUBY

workspace=$(mktemp -d)
trap 'rm -rf -- "$workspace"' EXIT
export RELEASE_HUB_BUNDLE="$workspace/bundle" CALLS="$workspace/calls"
export GITHUB_ACTIONS=true GITHUB_EVENT_NAME=workflow_dispatch GITHUB_REPOSITORY_ID=1501464936
export GITHUB_REF=refs/heads/main GITHUB_SHA=0123456789abcdef0123456789abcdef01234567 ACR_NAME=acrmrhfixture
images=./scripts/release-images.sh

# Stub both clients. No credentials, daemon, sign-in or real push is involved.
cat > "$workspace/az" <<'STUB'
#!/usr/bin/env bash
echo "az $*" >> "$CALLS"
[[ "$*" == "acr login --name acrmrhfixture" ]]
STUB
cat > "$workspace/docker" <<'STUB'
#!/usr/bin/env bash
echo "docker $*" >> "$CALLS"
case "$1 $2" in
    "image save") echo fixture > "$4" ;;
    "image load"|"image tag"|"logout "*) ;;
    "image inspect") echo "${MISSING_IMAGE:-$5}" ;;
    "image push")
        [[ "$3" == "acrmrhfixture.azurecr.io/"*":$GITHUB_SHA" ]] || exit 1
        digest=$(printf %s "$3" | sha256sum | cut -d ' ' -f1)
        echo "$GITHUB_SHA: digest: sha256:${BAD_DIGEST:-$digest} size: 100" ;;
    *) exit 1 ;;
esac
STUB
chmod +x "$workspace/az" "$workspace/docker"
export PATH="$workspace:$PATH"

reject() {
    if "$images" "$1" >"$workspace/result" 2>&1; then
        echo "Unexpected success for $2" >&2
        exit 1
    fi
    grep -F "$2" "$workspace/result" >/dev/null || { cat "$workspace/result" >&2; exit 1; }
}

"$images" pack "sha256:$(printf '%064d' 1)" "sha256:$(printf '%064d' 2)" "sha256:$(printf '%064d' 3)"
: > "$CALLS"
GITHUB_SHA=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa reject restore 'Unexpected candidate manifest'
GITHUB_REF=refs/heads/other reject publish 'manual run'
GITHUB_EVENT_NAME=pull_request reject publish 'manual run'
GITHUB_REPOSITORY_ID=123 reject publish 'manual run'
ACR_NAME=external.example reject publish 'Invalid sandbox registry'
echo damaged >> "$RELEASE_HUB_BUNDLE/images.tar"
reject restore 'checksum mismatch'
[[ ! -s "$CALLS" ]]

echo fixture > "$RELEASE_HUB_BUNDLE/images.tar"
MISSING_IMAGE=unknown reject restore 'Missing tested image'
"$images" restore
BAD_DIGEST=bad reject publish 'Missing registry digest'
[[ ! -f "$RELEASE_HUB_BUNDLE/release.json" ]]

: > "$CALLS"
"$images" publish
[[ "$(grep -c '^docker image push ' "$CALLS")" == 3 ]]
for service in portal worker mock-erp; do
    ref="$ACR_NAME.azurecr.io/$service:$GITHUB_SHA"
    image=$(jq -r --arg name "$service" '.images[$name]' "$RELEASE_HUB_BUNDLE/manifest.json")
    grep -Fx "docker image tag $image $ref" "$CALLS" >/dev/null
    digest=$(printf %s "$ref" | sha256sum | cut -d ' ' -f1)
    jq -e --arg key "${service/-/_}_digest" --arg digest "sha256:$digest" '.[$key] == $digest' \
        "$RELEASE_HUB_BUNDLE/release.json" >/dev/null
done
jq -e --arg sha "$GITHUB_SHA" '
    .commit == $sha and .registry == "acrmrhfixture.azurecr.io" and .migration_digest == .portal_digest' \
    "$RELEASE_HUB_BUNDLE/release.json" >/dev/null
echo "PASS: delivery lock, candidate validation and simulated publication of three images."
