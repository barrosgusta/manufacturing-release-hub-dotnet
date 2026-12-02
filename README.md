# Manufacturing Release Hub

A local .NET demo for reviewing and publishing revisions of a manufacturing bill of materials. Import a fictional assembly, review added, updated and removed components, approve the proposed revision, and follow delivery to a mock ERP.

## Run locally

Install the .NET 11 SDK and PostgreSQL 18 server binaries. On macOS, Homebrew provides the server binaries with `brew install postgresql@18`. The scripts also use Bash, OpenSSL and curl.

```bash
./scripts/dev.sh
```

Open [localhost:5188](http://127.0.0.1:5188). Select **Load sample**, **Preview changes**, and **Approve and publish**. The sample adds a crossbar subassembly, changes an upright quantity, removes a brace, and preserves a safety tag maintained in the ERP. The portal uses a fixed fictional reviewer and runs on loopback. Paste JSON or choose a file up to 64 KB. The preview preserves the exact quantities in the submitted BOM.

The mock ERP commits the new version and deliberately returns HTTP 503 on its first acknowledgement. The worker schedules a retry and sends the same release ID. The ERP returns the saved receipt and the portal shows **Retry scheduled**, followed by **Published**. You can inspect [the mock ERP receipts](http://127.0.0.1:5189/api/assemblies/FRAME-01/receipts) while the demo is running.

The launcher prints the publishing worker PID and restarts that process if it exits. You can stop the announced worker PID during a demo to see the replacement continue against the same database. Ctrl+C stops the full demo and clears the disposable fixture databases. Restart the script to replay the original scenario. Set `PG_BIN` to the PostgreSQL `bin` directory if it is outside PATH. Use `RELEASE_HUB_WEB_PORT`, `RELEASE_HUB_ERP_PORT`, and `RELEASE_HUB_PG_PORT` if the default ports are occupied.

## Architecture

The Blazor portal and ASP.NET Core API create an immutable diff from the current ERP snapshot. Approval and a publish job commit in one PostgreSQL transaction. A separate .NET worker leases due jobs, records each attempt, and handles transient errors with bounded retries. An expired lease lets the worker recover a job after interruption. The mock ERP has its own database and stores the release receipt in the same transaction as its assembly update. It checks the receipt before the expected ERP version so an acknowledged replay returns the original result.

A definitive ERP version conflict ends the job and calls for a new preview and approval. If an acknowledgement is still uncertain when publishing stops, the job enters **Needs reconciliation**. The worker checks the ERP by release ID without submitting another publish. A missing receipt leaves the outcome open, and a matching receipt records the published ERP version. The demo retains manual ERP lines through both diff generation and publishing. The fixture database and fault injection are designed for local development.

## Verify

```bash
./scripts/test.sh
```

The tests exercise the HTTP endpoints, EF Core migrations, worker dispatch, and the real PostgreSQL constraints. They prove one ERP receipt after concurrent dispatch and a post-commit retry, with the manual line preserved. They also cover reclaiming an interrupted worker’s lease, reconciliation after every publish acknowledgement is lost, exact quantity rendering, and rejection of a stale ERP preview.

On a Docker-capable machine, `dotnet test` runs the same tests with Testcontainers and the official PostgreSQL 18 image.

GitHub Actions builds the Release configuration and runs this PostgreSQL integration suite on pull requests and pushes to `main`.
