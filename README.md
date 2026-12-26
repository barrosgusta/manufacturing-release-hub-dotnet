# Manufacturing Release Hub

A local .NET demo for reviewing and publishing revisions of a manufacturing bill of materials. Import a fictional assembly, review added, updated and removed components, approve the proposed revision, and follow delivery to a mock ERP.

Try it without an account, or [configure Microsoft Entra ID](docs/entra-id.md) to split import, approval and read-only access between users. The integration tests exercise both modes offline using locally signed tokens.

## Run locally

### With Docker Compose

With Docker, Buildx, Compose v2 or later, Bash and OpenSSL installed, run

```bash
./scripts/compose.sh
```

Open [the portal](http://127.0.0.1:5188). Select **Load sample**, **Preview changes**, then **Approve and publish**. The mock ERP commits the change and loses its first acknowledgement. In **Operations**, look for two attempts and one published release. The [ERP receipts](http://127.0.0.1:5189/api/assemblies/FRAME-01/receipts) should show one receipt at version 2 on a fresh volume.

Compose builds the portal, worker and mock ERP from [one multi-stage Dockerfile](Dockerfile). The .NET services run as a non-root user and report readiness through `/health`. A one-shot `migrate` job uses the portal image with a separate schema owner. The portal and worker wait for it to succeed and for the ERP to be healthy. Their database role can append audit records and read migration history. The mock ERP owns its own database.

This is a local Development demo. Only the portal and mock ERP publish host ports, both on `127.0.0.1`. Keep those bindings local. The portal accepts the Docker bridge gateway as a peer in this mode and still requires a loopback Host and a matching Origin when present. For Entra sign-in use the [native or Aspire launchers](docs/entra-id.md).

The launcher generates random credentials in the ignored `.env.compose` file on first use. Keep it private and retain it while the PostgreSQL volume exists. For a background run, use `./scripts/compose.sh up --build -d --wait`. Use `./scripts/compose.sh down` to stop and preserve the data. Use `./scripts/compose.sh down --volumes` only to discard the demo databases and replay the sample from scratch.

### Native prerequisites

For the two launchers below, install the .NET 11 SDK and PostgreSQL 18 server binaries. On macOS, Homebrew provides the server binaries with `brew install postgresql@18`. The scripts also use Bash, OpenSSL and curl.

### With the Aspire dashboard

```bash
./scripts/aspire.sh
```

The script restores the pinned Aspire CLI and creates two disposable databases on a local PostgreSQL instance (port `55490` by default). The AppHost starts **mock-erp**, **portal** and **worker** in dependency order. Open the private dashboard login URL printed in the terminal, then follow the **portal** HTTP link. The dashboard uses HTTP on loopback. Keep its login token local. Press Ctrl+C to stop the demo and remove its databases.

If you prefer containerized PostgreSQL, run `dotnet tool restore` and `dotnet aspire run` from the repo root with Docker running. The AppHost will provision PostgreSQL 18 and both databases.

#### Follow a failed acknowledgement

1. In the portal, select **Load sample**, **Preview changes**, then **Approve and publish**. Watch the history change from **Retry scheduled** to **Published**.
2. In **Traces**, find `release.approve`. The worker's two `publish.attempt` spans share the approval trace. The first ERP call committed the revision before returning a deliberate HTTP 503. The second returned HTTP 200 with the saved receipt. The trace shows an error for that first request even though the release succeeded.
3. In **Structured logs**, search for the release ID from the portal URL to see the import, approval, dispatch and ERP records. Import is a separate user action with its own trace.
4. In **Metrics**, select **ReleaseHub**. For a fresh sample, expect two `releasehub.publish.attempts`, one `releasehub.erp.commits` and one `releasehub.erp.replays`. Check `/api/assemblies/FRAME-01/receipts` on **mock-erp** to confirm one durable receipt at version 2.

With the .NET SDK on PATH, you can also inspect the running demo from a second terminal in the repo root.

```bash
dotnet aspire describe
dotnet aspire otel spans --search publish.attempt
dotnet aspire otel logs --search "ERP receipt"
```

### Without Aspire

```bash
./scripts/dev.sh
```

Open [localhost:5188](http://127.0.0.1:5188). Select **Load sample**, **Preview changes**, and **Approve and publish**. The sample adds a crossbar subassembly, changes an upright quantity, removes a brace, and preserves a safety tag maintained in the ERP. Paste JSON or choose a file up to 64 KB. The preview preserves the exact quantities in the submitted BOM.

The mock ERP commits the new version and deliberately returns HTTP 503 on its first acknowledgement. The worker schedules a retry and sends the same release ID. The ERP returns the saved receipt and the portal shows **Retry scheduled**, followed by **Published**. You can inspect [the mock ERP receipts](http://127.0.0.1:5189/api/assemblies/FRAME-01/receipts) while the demo is running.

The launcher prints the publishing worker PID and restarts that process if it exits. You can stop the announced worker PID during a demo to see the replacement continue against the same database. Ctrl+C stops the full demo and clears the disposable fixture databases. Restart the script to replay the original scenario. Set `PG_BIN` to the PostgreSQL `bin` directory if it is outside PATH. Use `RELEASE_HUB_WEB_PORT`, `RELEASE_HUB_ERP_PORT`, and `RELEASE_HUB_PG_PORT` if the default ports are occupied.

## Architecture

The Blazor portal and ASP.NET Core API create an immutable diff from the current ERP snapshot. Approval and a publish job commit in one PostgreSQL transaction. A separate .NET worker leases due jobs, records each attempt, and handles transient errors with bounded retries. An expired lease lets the worker recover a job after interruption. The mock ERP has its own database and stores the release receipt in the same transaction as its assembly update. It checks the receipt before the expected ERP version so an acknowledged replay returns the original result.

A definitive ERP version conflict ends the job and calls for a new preview and approval. If an acknowledgement is still uncertain when publishing stops, the job enters **Needs reconciliation**. The worker checks the ERP by release ID without submitting another publish. A missing receipt leaves the outcome open, and a matching receipt records the published ERP version. The demo retains manual ERP lines through both diff generation and publishing. The fixture database and fault injection are designed for local development.

### Azure infrastructure

The [Terraform sandbox](infra/azure/README.md) models a private Azure Container Apps environment, two PostgreSQL databases, an image registry and Key Vault. It separates infrastructure setup, a manual migration job and the running services. The portal requires Entra, the mock ERP accepts only internal traffic, and the worker has no ingress.

Run `./scripts/test-terraform.sh` with Terraform 1.17.x to validate the configuration and test the plans locally. The tests use a mocked Azure provider and synthetic inputs. They need no Azure subscription and create no cloud resources. A real deployment would incur charges.

### Identity and permissions

All launchers default to a local Development demo. The server simulates a handoff in one browser. Alex Demo imports the revision, Morgan Demo reviews it and Riley Demo handles recovery. Starting the web app directly requires an explicit authentication mode. Missing or invalid Entra settings stop startup.

In [Entra mode](docs/entra-id.md), the Blazor portal uses OpenID Connect and a secure session cookie. The API accepts delegated access tokens for its own audience. Both enforce the same role policies on the server.

| App role | Read releases and operations | Import a BOM | Approve and publish | Request recovery |
| --- | :---: | :---: | :---: | :---: |
| `Release.Viewer` | Yes | No | No | No |
| `Release.Importer` | Yes | Yes | No | No |
| `Release.Approver` | Yes | No | Yes | No |
| `Release.Operator` | Yes | No | No | Yes |

**Two-person approval** applies even when an Entra user holds both write roles. The service compares tenant and object IDs under a row lock. PostgreSQL also checks that new approvals have distinct identities. Repeated approval by an eligible reviewer preserves the first approver and the original job. An older pending revision with no recorded importer needs a fresh import.

### Review a release

1. Preview the sample and open **Release inbox**. Approvers see **Ready for me**, which excludes their own imports. Select **Refresh** to check for new work.
2. Open the assembly and compare quantities. Select **Approve and publish**. The audit trail shows who imported the revision, who approved it and how each delivery attempt ended. After approval, **Publish history** shows each attempt, its start time and the outcome.
3. Return to **All releases** and filter by **Published**. Search by assembly or revision. Each page contains up to ten releases, newest first.

The API exposes the same list at `GET /api/releases?q=frame&status=Ready&page=1`. Omit `status` for all releases. Supported values are `Ready` (approvers only), `InReview`, `Pending`, `Publishing`, `NeedsReconciliation`, `Failed` and `Published`. The list query projects summary fields in PostgreSQL. Use `GET /api/releases/{id}` for the full plan, attempts and ordered audit entries.

Each business event commits with its corresponding state change. A PostgreSQL trigger blocks updates, deletes and truncation of the audit table. The application returns actor display names and keeps identity keys in the database. The migration preserves historical approvals and starts recording events from installation onward.

### Recover a delivery

Open **Operations** to see unconfirmed, failed, in-progress and published releases. **Needs attention** combines failures and missing receipts. The dashboard refreshes every five seconds, pausing while you enter a reason. Use the assembly link to inspect its audit trail.

| Situation | Safe next step |
| --- | --- |
| Five attempts ended in rate limiting with no uncertain writes | After the ERP's wait expires, **Retry delivery** queues a single attempt using the original release ID and approved plan. |
| The ERP may have committed | **Check receipt** brings forward the next automatic lookup. The worker only reads the receipt. A missing or mismatched receipt leaves the release unconfirmed. |
| Stale ERP version, permanent rejection or failure predating recovery tracking | Review the failure and import a fresh revision for independent approval. Manual delivery is unavailable. |

To try both recovery actions, use a fresh local demo with the mock ERP's optional failure simulation.

```bash
Erp__RecoveryDemo=true ./scripts/dev.sh
# Or with a fresh Compose volume
Erp__RecoveryDemo=true ./scripts/compose.sh
# Or with the Aspire dashboard
Erp__RecoveryDemo=true ./scripts/aspire.sh
```

1. Load the sample, preview it and approve it. Select **Operations** and **In progress**. The mock ERP rejects its first five writes with HTTP 429 before committing anything. Allow about 35 seconds for backoff.
2. Under **Needs attention**, select **Retry delivery**, enter a short reason and confirm. This attempt commits ERP version 2 but loses the acknowledgement. The first receipt lookup also misses.
3. Select **Check receipt** and confirm a reason. If you wait 30 seconds the automatic check can finish first. Open **Published** and follow the assembly link. The audit trail shows both requests when completed manually, and the mock ERP still has one receipt.

The API lists ten jobs per page at `GET /api/operations?filter=attention&page=1`. The other filters are `reconciliation`, `failed`, `active` and `published`. For eligible rows, an operator can send `POST /api/operations/{releaseId}/recovery` using the current `availableAction` and `recoveryVersion` as `action` and `version`. For example, a first retry might use this body.

```json
{ "action": "RetryDelivery", "version": 0, "reason": "ERP capacity restored" }
```

Use `CheckReceipt` for a lookup. Reasons are required, limited to 240 characters and visible in the audit trail. Leave out credentials and personal information. HTTP 202 means the request was queued. The worker performs the actual operation. The server locks the job, checks its version, lease, state and timing, then records the authenticated operator and reason in the same transaction. A stale or unavailable action returns HTTP 409. Refresh the dashboard before deciding what to do next.

### Observability and health

The portal persists the W3C trace parent with the publish job at approval. A replacement worker can resume that trace after a restart. Jobs created without tracing still run. OpenTelemetry exports traces, structured logs and metrics when `OTEL_EXPORTER_OTLP_ENDPOINT` is configured. Release IDs are kept out of metric labels. Counters describe activity during a process lifetime. The ERP receipt is the durable record.

The `publish.recovery.request` span and `releasehub.publish.recoveries` counter track accepted operator requests. The [operations tests](tests/ReleaseHub.IntegrationTests/OperationsTests.cs) verify backoff, competing requests, lease protection and receipt recovery without another ERP write.

`/alive` checks the HTTP process. `/health` checks each service's own PostgreSQL connection. The Aspire worker also reports unhealthy after 30 seconds without a successful queue poll. Under `dev.sh` the worker runs without an HTTP listener.

## Verify

```bash
./scripts/test.sh
```

The tests exercise the HTTP endpoints, EF Core migrations, worker dispatch, and the real PostgreSQL constraints. They prove one ERP receipt after concurrent dispatch and a post-commit retry, with the manual line preserved. They also cover reclaiming an interrupted worker’s lease, reconciliation after every publish acknowledgement is lost, exact quantity rendering, rejection of a stale ERP preview, trace continuity, business counters and readiness during a database outage.

On a Docker-capable machine, `dotnet test` runs the same tests with Testcontainers and the official PostgreSQL 18 image.

The [access tests](tests/ReleaseHub.IntegrationTests/AccessTests.cs) replace Entra discovery and token exchange locally. They exercise the real sign-in callback, session cookie, sign-out protection, API token validation, self-approval denial and competing reviewers without tenant credentials. The [workflow tests](tests/ReleaseHub.IntegrationTests/WorkflowTests.cs) cover pagination, legacy data, append-only history and rollback when an audit write fails.

### Recover from a real worker crash

With Docker Compose, Bash, OpenSSL, curl and jq available, run

```bash
./scripts/test-containers.sh
```

The test builds the images in an isolated Compose project with random loopback ports, disposable credentials and a fresh PostgreSQL volume. It imports and approves a sample, then waits for the durable ERP receipt while the mock ERP holds the HTTP response. It sends `SIGKILL` to the worker and confirms the hub still shows **Publishing**. A new worker waits for the real 30-second lease to expire and retries the same release.

The test checks the audit sequence, the approved BOM including the manual line, and the original receipt at version 2. Two delivery attempts must produce exactly one ERP update. The test removes its own containers, images and volume on exit.

### CI and delivery

On pull requests and pushes to `main`, [GitHub Actions](.github/workflows/ci.yml) runs three read-only jobs in parallel.

- Build the Release configuration and run the PostgreSQL integration suite.
- Test the delivery safeguards, build the containers and verify worker crash recovery.
- Validate Terraform and test the Azure plans with a mocked provider.

The [manual delivery workflow](.github/workflows/delivery.yml) reuses these checks on private `main` and saves the exact three application images exercised by the crash test for one day. **Azure sign-in, registry publishing and deployments are disabled.** The [delivery guide](docs/delivery.md) explains the Azure OIDC trust boundary, artifact verification and how to test the workflow locally.
