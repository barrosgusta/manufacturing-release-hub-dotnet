# Private Azure sandbox

This Terraform root models a single-region Release Hub sandbox using synthetic manufacturing data. It has been tested locally with a mocked provider. No live Azure deployment or real Entra sign-in has been verified.

## Verify locally

Install Terraform 1.17.x and run this from the repository root.

```bash
./scripts/test-terraform.sh
```

The script checks formatting, initializes the locked AzureRM provider with backend initialization disabled, validates the configuration and runs [plan-only tests](tests/). The first run downloads the provider. [Terraform's mock provider](https://developer.hashicorp.com/terraform/language/tests/mocking) supplies synthetic Azure responses. No Azure login, subscription, Docker daemon or real password is needed.

The tests cover a first plan with unknown resource IDs, each rollout stage, the network boundary, role assignments, image digests and configuration errors. They cannot confirm Azure capacity, routing, permissions or application behavior on the platform. Run the [container crash test](../../docs/reliability.md#recover-from-a-real-worker-crash) separately to verify the publish guarantee against PostgreSQL.

## Network and trust boundaries

```mermaid
flowchart LR
  Browser[Browser on connected network] -->|HTTPS| LB[Private load balancer]
  subgraph ACA[Internal Container Apps environment]
    LB --> Portal[Blazor portal and API]
    Portal -->|HTTPS| ERP[Mock ERP]
    Worker[Publishing worker] -->|HTTPS| ERP
    Migrate[Manual migration job]
  end
  subgraph PG[PostgreSQL 18]
    Hub[(release_hub)]
    Fixture[(mock_erp)]
  end
  Portal --> Hub
  Worker --> Hub
  Migrate -->|Schema owner| Hub
  ERP --> Fixture
```

- The virtual network uses `10.42.0.0/16`. It separates Container Apps, PostgreSQL and private endpoints. Private DNS links the environment, database server, registry and vault to that network.
- In an [internal Container Apps environment](https://learn.microsoft.com/en-us/azure/container-apps/ingress-overview), `external_enabled = true` on the portal publishes it to the private load balancer. The mock ERP uses [environment-only ingress](https://learn.microsoft.com/en-us/azure/container-apps/connect-apps). The worker polls PostgreSQL continuously and exposes only its health listener to the platform.
- TLS terminates at ingress. In Entra mode the portal accepts the forwarded scheme from one hop in the delegated subnet. It restricts host names to the portal FQDN. Probes send that host header. The native launcher and Compose keep their original defaults.
- The portal runs one replica for the Blazor circuit. The worker also keeps one replica, since an idle polling worker cannot wake itself from zero. The sandbox uses a burstable database with seven days of backups. It has no high-availability or regional failover configuration.

## Staged rollout contract

**A live deployment would incur charges.** The design includes a [Premium registry for Private Link](https://learn.microsoft.com/en-us/azure/container-registry/container-registry-private-link), private endpoints, PostgreSQL and running replicas. The [delivery workflow](../../docs/delivery.md) stops at a GitHub artifact. Terraform defaults to `enable_github_publisher = false`, so the foundation creates no GitHub identity, federated credential or push grant. Neither a migration nor an infrastructure or application deployment runs in GitHub Actions.

| Stage | Inputs | Result |
| --- | --- | --- |
| Foundation | `location`, unique `suffix`, `tenant_id` and ephemeral `postgres_admin_password` | Network, registry, vault, identities and two empty databases. No job or apps. |
| Migration | Add `migration_digest` for the portal image | Defines a manual, single-replica job running `--migrate`. Job creation does not execute it. |
| Runtime | After successful migration, set `runtime` with three image digests and two Entra client IDs | Enables portal, worker and mock ERP. Portal startup fails if migrations are pending. |

Before any real rollout, select a subscription and region, review costs and address ranges, register the required Azure resource providers, configure protected remote state with locking, and arrange private network access for the operator and image publisher. Terraform automatic provider registration is disabled. No remote backend or deployment credentials are configured here.

### Bootstrap and secrets

The administrator password is an ephemeral input passed to a [write-only argument](https://developer.hashicorp.com/terraform/language/manage-sensitive-data/write-only). Supply it from a secure runtime source and increment `postgres_password_version` on rotation. Keep all credentials out of version control. Protect state and plans even when using write-only inputs.

On a dedicated, newly created sandbox server, [bootstrap.sql](bootstrap.sql) is the separate psql step for the database administrator. It assumes both databases already exist, restricts cross-database access and creates three login roles without passwords. Assign distinct passwords securely, for example with psql's interactive `\password` command. The migration job grants the runtime role access to the application tables. The mock ERP initializes its own schema.

Populate the following secrets through a private connection to Key Vault. Use Npgsql connection strings with the server FQDN from `postgres_host` and `SSL Mode=VerifyFull`. Terraform manages references and grants without reading the secret values.

| Secret | Value | Readers |
| --- | --- | --- |
| `hub-migrator` | `release_hub` connection as `hub_migrator` | Migration job |
| `hub-runtime` | `release_hub` connection as `hub_runtime` | Portal and worker |
| `erp-runtime` | `mock_erp` connection as `mock_erp` | Mock ERP |
| `portal-client` | Portal registration client secret | Portal |

Each workload has its own managed identity with registry pull access and secret-level read access. Publish the [Dockerfile](../../Dockerfile) targets under the matching repository names `portal`, `worker` and `mock-erp`. Supply their immutable `sha256:` digests. Use the portal image for the migration job. Allow time for role assignments to propagate.

Configure distinct portal and API registrations following the [Entra guide](../../docs/entra-id.md). Replace the local origin with `portal_origin` for the sign-in and sign-out URLs. Verify private DNS, outbound Entra connectivity, the incoming proxy address and the HTTPS callback in the target environment. The local demo authentication mode and simulated ERP failures stay disabled.

### Migration and verification

Explicitly start the migration job and confirm successful completion before enabling new application images. For later releases, keep the previous `runtime` values while staging a new `migration_digest`. Removing `runtime` would plan removal of the running apps. Use backward-compatible migrations so the previous images can continue serving requests. Terraform cannot verify job execution or database compatibility.

Check `/alive`, `/health`, role-based sign-in, two-person approval, the resulting audit events and the single ERP receipt before accepting any deployment. A real rollout also needs decisions on persistent ASP.NET Core data protection keys, monitoring, restores and operational ownership.
