# Publishing and recovery

[Walkthrough](walkthrough.md) · [Recovery drill](local-demo.md#recover-a-delivery) · [Worker crash test](#recover-from-a-real-worker-crash)

## What happens when the ERP commits but the reply is lost?

The [portal](../src/ReleaseHub.Core/ReleaseService.cs) reads the current assembly and saves a proposed revision against that ERP version. An eligible second user approves the saved plan. A row lock serializes competing approvals. The approval, audit entry and publish job share one PostgreSQL transaction.

```mermaid
sequenceDiagram
    participant Hub as Hub database
    participant Worker as Publishing worker
    participant ERP as Mock ERP
    Worker->>Hub: Lease the approved job
    Worker->>ERP: Publish R2 with release ID
    Note over ERP: Commit version 2<br/>and the receipt
    ERP-->>Worker: HTTP 503 after commit
    Worker->>Hub: Record attempt and schedule retry
    Worker->>Hub: Lease the same job when due
    Worker->>ERP: Resend the same approved request
    ERP-->>Worker: HTTP 200 with original receipt
    Worker->>Hub: Mark published at ERP version 2
```

The [worker](../src/ReleaseHub.Core/PublishDispatcher.cs) claims a due job with `FOR UPDATE SKIP LOCKED` and a 30-second lease. The lease allows a replacement worker to pick up interrupted work. It cannot tell the replacement whether the first request reached the ERP.

The [mock ERP](../src/ReleaseHub.MockErp/Program.cs) locks the assembly row and looks up the release ID **before** checking the expected version. The first write has already advanced the version, so reversing these checks would reject a legitimate retry. A replay must match the assembly and request hash. A new release with a stale version needs a fresh preview and approval.

The worker can send a request more than once. Preventing duplicate updates depends on the ERP storing its receipt and assembly change atomically. A real integration would need an equivalent idempotency contract.

## When the outcome remains uncertain

After bounded retries, an unconfirmed write enters **Needs reconciliation**. The worker looks up the receipt by release ID without resubmitting the change. A matching receipt confirms delivery. A missing receipt leaves the outcome open because the first write may still be in flight. See [operator actions and their limits](local-demo.md#recover-a-delivery).

## Verify

Install the [native prerequisites](local-demo.md#native-prerequisites) and run the suite from the repository root.

```bash
./scripts/test.sh
```

The [publish recovery tests](../tests/ReleaseHub.IntegrationTests/PublishRecoveryTests.cs) run alongside the full integration suite. The tests exercise the HTTP endpoints, EF Core migrations, worker dispatch, and the real PostgreSQL constraints. They prove one ERP receipt after concurrent dispatch and a post-commit retry, with the manual line preserved. They also cover reclaiming an interrupted worker’s lease, reconciliation after every publish acknowledgement is lost, exact quantity rendering, rejection of a stale ERP preview, trace continuity, business counters and readiness during a database outage.

On a Docker-capable machine, `dotnet test` runs the same tests with Testcontainers and the official PostgreSQL 18 image.

The [access tests](../tests/ReleaseHub.IntegrationTests/AccessTests.cs) replace Entra discovery and token exchange locally. They exercise the real sign-in callback, session cookie, sign-out protection, API token validation, self-approval denial and competing reviewers without tenant credentials. The [workflow tests](../tests/ReleaseHub.IntegrationTests/WorkflowTests.cs) cover pagination, legacy data, append-only history and rollback when an audit write fails.

### Recover from a real worker crash

Install the [Compose prerequisites](local-demo.md#with-docker-compose), curl and jq to reproduce this failure locally.

```bash
./scripts/test-containers.sh
```

The test builds the images in an isolated Compose project with random loopback ports, disposable credentials and a fresh PostgreSQL volume. It imports and approves a sample, then waits for the durable ERP receipt while the mock ERP holds the HTTP response. It sends `SIGKILL` to the worker and confirms the hub still shows **Publishing**. A new worker waits for the real 30-second lease to expire and retries the same release.

The test checks the audit sequence, the approved BOM including the manual line, and the original receipt at version 2. Two delivery attempts must produce exactly one ERP update. The test removes its own containers, images and volume on exit.

### CI and delivery

On pull requests and pushes to `main`, [GitHub Actions](../.github/workflows/ci.yml) runs three read-only jobs in parallel.

- Build the Release configuration and run the PostgreSQL integration suite.
- Test the delivery safeguards, build the containers and verify worker crash recovery.
- Validate Terraform and test the Azure plans with a mocked provider.

The [manual delivery workflow](../.github/workflows/delivery.yml) can package images only on the configured repository’s private `main` branch. It reuses these checks and retains the three tested application images for one day. Public repositories skip this job. **Azure sign-in, registry publishing and deployments are disabled.** The [delivery guide](delivery.md) explains the Azure OIDC trust boundary, artifact verification and how to test the workflow locally.
