# Delivery from GitHub Actions

Only the configured repository’s private `main` branch can run a manual candidate and retain the tested images for one day. Public visibility skips the candidate job. No job can sign in to Azure, push images, run a migration or change Azure resources. The local demo works without any of these settings.

## What a candidate contains

On the default branch, **Actions → Delivery candidate → Run workflow** accepts no inputs. The [workflow](../.github/workflows/delivery.yml) checks this repository's numeric ID, private visibility and `refs/heads/main`. It calls [CI](../.github/workflows/ci.yml) at the same commit. Push and pull request runs skip packaging.

Once the crash test proves the replacement worker recovered with one ERP receipt, the container job reads the running containers' image IDs. It exports the portal, worker and mock ERP before removing the test stack. The archive excludes the database, volumes and runtime credentials. The accompanying `manifest.json` records the commit, archive checksum and image IDs. Require all three jobs to pass before using the candidate, even if an artifact is already visible.

## Verify offline

Run the safeguard tests with Bash, Ruby's standard YAML library, jq and sha256sum. These tests use fake Azure and Docker commands. The [Terraform tests](../infra/azure/tests/sandbox.tftest.hcl) exercise the disabled and opt-in plans with a mocked provider.

```bash
./scripts/test-delivery.sh
./scripts/test-terraform.sh
```

To exercise the real image handoff, use a clean checkout with [the container test prerequisites](reliability.md#recover-from-a-real-worker-crash) and space for a temporary archive. This loads three images into the local Docker engine.

```bash
export RELEASE_HUB_BUNDLE="$(mktemp -d)/candidate"
./scripts/test-containers.sh
./scripts/release-images.sh restore
cat "$RELEASE_HUB_BUNDLE/manifest.json"
```

The normal container test skips export when `RELEASE_HUB_BUNDLE` is unset. The restore step checks the commit, checksum, expected services and loaded image IDs. GitHub additionally verifies the downloaded artifact digest and selects the artifact by the ID returned by the same run.

## Azure trust and future publication

Two independent controls keep publishing off. The publisher job has a literal `false` condition guarded by a regression test. Only that skipped job declares `id-token: write`. Separately, [Terraform](../infra/azure/delivery.tf) defaults to `enable_github_publisher = false`. Repository variables and manual dispatch cannot enable the job.

Before considering a reviewed change to those controls, confirm each prerequisite.

1. Protect `main` and require review of workflow and script changes. The [GitHub OIDC subject](https://docs.github.com/en/actions/reference/security/oidc#immutable-subject-claims) covers the repository and branch. Any workflow granted OIDC permission on that branch could request a matching token. Adding a GitHub environment changes the default subject and requires a new trust review.
2. Confirm the expected claims with the tenant administrator. The issuer is `https://token.actions.githubusercontent.com`, the [Azure audience](https://learn.microsoft.com/en-us/azure/developer/github/connect-from-azure-openid-connect) is `api://AzureADTokenExchange` and the expected subject is `repo:barrosgusta@59765082/manufacturing-release-hub-dotnet@1501464936:ref:refs/heads/main`. Live token exchange remains unverified.
3. Review cost and network access for the [sandbox](../infra/azure/README.md). The optional publisher uses its own managed identity with [AcrPush](https://learn.microsoft.com/en-us/azure/container-registry/container-registry-rbac-built-in-roles-overview) scoped to that one registry. It receives no application, database, vault or infrastructure management grant. The four workload identities retain pull access.
4. Restrict a disposable Linux x64 runner to trusted delivery runs. The `release-hub-private` label selects it but provides no access control. Require isolated execution, Docker, Azure CLI, jq, sha256sum and [private registry connectivity](https://learn.microsoft.com/en-us/azure/container-registry/container-registry-private-link). Keep pull requests and ordinary CI on GitHub-hosted runners. Destroy the private runner and its disks after each job.
5. Supply the non-secret Actions variables `AZURE_CLIENT_ID` and `ACR_NAME` from the optional `github_publisher` output, plus `AZURE_TENANT_ID` and `AZURE_SUBSCRIPTION_ID`. Never store an Azure client secret or a registry password in GitHub.

After a future unlock, the publisher would restore the verified images before OIDC sign-in, tag each with the full commit SHA and push without rebuilding. Only a complete set of registry digests produces `release.json`. A failed push can leave partial tags. Never roll out a tag or a partial set. Use the portal digest for the migration and follow the [separate staged rollout](../infra/azure/README.md#staged-rollout-contract) for the runtime. The release record is evidence for review and is never automatically applied.
