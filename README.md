# Manufacturing Release Hub

[![CI on main](https://github.com/barrosgusta/manufacturing-release-hub-dotnet/actions/workflows/ci.yml/badge.svg?branch=main&event=push)](https://github.com/barrosgusta/manufacturing-release-hub-dotnet/actions/workflows/ci.yml)

A .NET 11 application for reviewing manufacturing bills of materials (BOMs) and publishing approved revisions to an ERP.

**What if the ERP saves a revision but the confirmation never arrives?** In this demo, the mock ERP commits the change and returns HTTP 503. The worker retries with the same release ID. The ERP returns its saved receipt, so two attempts produce one update.

[Watch the 50-second walkthrough (MP4)](docs/media/walkthrough.mp4?raw=1) · [Step-by-step screenshots](docs/walkthrough.md) · [Run locally](#run-locally)

![Published revision R2 with component changes, two delivery attempts, ERP version 2 and the audit trail](docs/media/published.png)

## Run locally

The demo uses a fictional frame assembly and simulates separate importer, reviewer and operator roles in one browser. No account or cloud subscription is required.

Install Docker with Buildx and Compose v2 or later, plus Bash and OpenSSL. Start the demo from the repository root.

```bash
./scripts/compose.sh
```

1. Open the [Blazor portal](http://127.0.0.1:5188). Select **Load sample**, then **Preview changes**.
2. Check that the upright quantity increases from two to four and the ERP-managed safety tag stays in place. Select **Approve and publish**.
3. After the retry, open **Operations → Published**. On a fresh volume, expect **two attempts** and [one ERP receipt](http://127.0.0.1:5189/api/assemblies/FRAME-01/receipts) at version 2.

Stop with Ctrl+C. Data persists between runs. The [local guide](docs/local-demo.md) covers replaying the sample, running without Docker and tracing the retry with Aspire and OpenTelemetry.

## Architecture

```mermaid
flowchart LR
    Portal["Blazor portal<br/>ASP.NET Core API"]
    Hub[("Hub database<br/>Jobs and audit")]
    Worker[".NET worker<br/>Leases and retries"]
    ERP["Mock ERP<br/>Receipt lookup"]
    Store[("ERP database<br/>BOM and receipts")]
    Portal --> Hub
    Hub <--> Worker
    Worker --> ERP
    ERP --> Store
    Portal -.->|Read current assembly| ERP
    classDef app fill:#edf3ff,stroke:#6485df,color:#172337
    classDef db fill:#f4f6fa,stroke:#8493ac,color:#172337
    classDef erp fill:#e3f7ef,stroke:#309274,color:#105a45
    class Portal,Worker app
    class Hub,Store db
    class ERP erp
```

The portal and worker share a PostgreSQL database. The mock ERP uses a second database and saves the assembly change and its receipt in one transaction. [Follow the retry step by step](docs/reliability.md).

| Failure | How the system handles it |
| --- | --- |
| Two reviewers approve at once | The [approval transaction](src/ReleaseHub.Core/ReleaseService.cs) locks the release and records one approval, audit entry and job. |
| The worker dies after the ERP commits | A [replacement worker](src/ReleaseHub.Core/PublishDispatcher.cs) reclaims the expired lease. The [ERP](src/ReleaseHub.MockErp/Program.cs) checks the release ID and request hash before checking the version. |
| Delivery remains uncertain | The worker switches to [receipt checks](docs/reliability.md#when-the-outcome-remains-uncertain) without resubmitting the change. |

## Verify the guarantees

[GitHub Actions](.github/workflows/ci.yml) runs three jobs on pull requests and pushes to `main`.

- [PostgreSQL integration tests](docs/reliability.md#verify) exercise concurrent approval, access controls, audit history and recovery.
- The [container crash test](docs/reliability.md#recover-from-a-real-worker-crash) kills the worker after the ERP commit and verifies that its replacement leaves the original receipt unchanged.
- [Terraform tests](infra/azure/README.md) validate the private Azure sandbox with a mocked provider.

[Microsoft Entra ID](docs/entra-id.md) is optional. CI uses locally signed test tokens. Live tenant sign-in and Azure deployment remain unverified. [Cloud publishing and deployments are disabled](docs/delivery.md).
