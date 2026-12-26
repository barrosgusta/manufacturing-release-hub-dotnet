# Microsoft Entra ID for local development

Use a test tenant with fictional users and sample assemblies. For the account-free demo, run `./scripts/dev.sh` or `./scripts/aspire.sh` without setting any credentials. The local demo simulates import, approval and recovery in one session. The demo handler checks the connection and host for loopback and only runs in Development. Keep the launchers, mock ERP and dashboard on your own machine. Do not expose them through a tunnel or reverse proxy.

## Register the portal and API

In the [Microsoft Entra admin center](https://entra.microsoft.com/), create two single-tenant app registrations for accounts in this directory. Record the **Directory (tenant) ID** and each **Application (client) ID**. Use the GUIDs from the overview pages.

### Release Hub Portal

1. Under **Authentication**, add a **Web** platform with both `https://localhost:7188/signin-oidc` and `https://localhost:7188/signout-callback-oidc` as redirect URIs. Use `https://localhost:7188/signout-oidc` for front-channel logout.
2. Leave implicit grants disabled. The [ASP.NET Core OpenID Connect handler](https://learn.microsoft.com/en-us/aspnet/core/security/authentication/configure-oidc-web-authentication?view=aspnetcore-11.0) uses the authorization code flow with PKCE. It requests `openid` and `profile` and issues a secure, HTTP-only session cookie.
3. Under **Certificates & secrets**, create a short-lived development client secret. Save its **value** directly in local user secrets as shown below. Only the portal needs this credential.

### Release Hub API

1. [Expose a delegated scope](https://learn.microsoft.com/en-us/entra/identity-platform/quickstart-configure-app-expose-web-apis) with application ID URI `api://<api-client-id>` and scope name `access_as_user`. Use a consent description that explains access to manufacturing releases as the signed-in user.
2. In the Microsoft Graph manifest, set [`api.requestedAccessTokenVersion`](https://learn.microsoft.com/en-us/graph/api/resources/apiapplication?view=graph-rest-1.0) to `2`. The API expects a v2 issuer for the configured tenant and the API client ID as audience.
3. For direct API calls, grant your test client the delegated permission `api://<api-client-id>/access_as_user` and consent per tenant policy. Request it with a signed-in user through that client. The Blazor portal calls the release service within the server process and needs no API permission.

### Assign roles

Under **App roles** on each registration, [create enabled roles for Users/Groups](https://learn.microsoft.com/en-us/entra/identity-platform/howto-add-app-roles-in-apps) with the exact values below. The portal reads roles from its ID token. The API reads roles from its own access token. Assign the appropriate roles under **Enterprise applications → Users and groups** for each application a user will access.

| Value | Allowed actions |
| --- | --- |
| `Release.Viewer` | Open an existing release and follow publish attempts |
| `Release.Importer` | Read releases, load the example BOM and import a revision |
| `Release.Approver` | Read releases and approve a revision for publication |
| `Release.Operator` | Read releases, request a permitted delivery retry or bring forward a receipt check |

All four roles can inspect **Operations**. Only `Release.Operator` can request recovery. Assign it on both registrations for a test user who needs portal and API access. To verify the boundary, start with `Authentication__Mode=Entra Erp__RecoveryDemo=true ./scripts/dev.sh` and follow the [recovery walkthrough](local-demo.md#recover-a-delivery). Confirm a viewer has no recovery controls and receives HTTP 403 for the recovery endpoint. The operator role alone grants no import or approval permissions.

An account without a recognized role has no workspace access. Use separate importer and approver accounts. A user with both roles can import revisions and approve other people's work. The server rejects self-approval even if the user changes roles after import. Sign out and back in to refresh assignments. Portal sessions expire after one hour.

## Configure the local web project

From the repository root, use Bash with the .NET 11 SDK and `jq`. Trust the ASP.NET Core localhost development certificate on your machine if needed. The native launcher's HTTPS readiness check and your browser both need to trust it.

```bash
dotnet dev-certs https --trust
web=src/ReleaseHub.Web
dotnet user-secrets set Entra:TenantId '<tenant-id>' --project "$web"
dotnet user-secrets set Entra:PortalClientId '<portal-client-id>' --project "$web"
dotnet user-secrets set Entra:ApiClientId '<api-client-id>' --project "$web"
read -rs -p 'Portal secret value (hidden) ' portal_secret
printf '\n'
printf '%s' "$portal_secret" | jq -Rs '{"Entra:ClientSecret": .}' | dotnet user-secrets set --project "$web"
unset portal_secret
```

[User secrets](https://learn.microsoft.com/en-us/aspnet/core/security/app-secrets?view=aspnetcore-11.0) live outside Git and are unencrypted on disk. Use only development credentials. Keep secrets, access tokens and browser cookies out of logs and issues. Remove the local secret with `dotnet user-secrets remove Entra:ClientSecret --project src/ReleaseHub.Web` and revoke the test credential in Entra when finished.

Choose one launcher and open [the portal](https://localhost:7188/).

```bash
Authentication__Mode=Entra ./scripts/dev.sh
# Or with the Aspire dashboard
Authentication__Mode=Entra ./scripts/aspire.sh
# Or with Aspire and Docker-managed PostgreSQL after dotnet tool restore
Authentication__Mode=Entra dotnet aspire run
```

If you change `RELEASE_HUB_WEB_PORT` for the native launcher, update the registered URLs to match. Entra mode requires HTTPS for the workspace and API. Aspire uses a separate loopback HTTP port for readiness. Only the anonymous `/health` and `/alive` probes accept HTTP. Starting the web project directly requires an explicit `Authentication:Mode`. Incomplete Entra settings, reused client IDs and Demo outside Development stop startup.

## Verify with test users

1. As an importer, load the sample and preview its changes. If you also have approval rights, select **New import** first. Verify that your revision appears in **All releases** and stays out of your own **Ready for me** queue. Keep the launcher running throughout the handoff.
2. In a separate browser profile as a viewer, find the revision under **All releases**. Verify that you can inspect the diff and that both write actions are absent.
3. As a different approver, open **Ready for me**, select the revision and choose **Approve and publish**. Verify the two identities in the audit trail, the retry after the simulated HTTP 503 and the final **Published** status. Open release details update automatically. Check for one mock ERP receipt as described in the [walkthrough](local-demo.md#follow-a-failed-acknowledgement).
4. Sign out. Opening the protected page again should start a new sign-in. To check the API independently, send the delegated access token in the `Authorization: Bearer` header on `GET /api/releases/{id}`. Try `POST /api/releases` as a viewer and expect HTTP 403.

The API [checks the token issuer, audience, tenant and user identity](https://learn.microsoft.com/en-us/entra/identity-platform/claims-validation) along with signature and lifetime. An invalid or missing bearer token, including a portal cookie by itself, gets HTTP 401. A valid token missing either the delegated scope or the required role gets HTTP 403. App-only access is unsupported. The database uses the tenant and user object IDs (`tid/oid`) for attribution. A request body cannot choose the reviewer.

## Verify without a tenant

Run `./scripts/test.sh --configuration Release` or `dotnet test --configuration Release` with Docker. The [test identity provider](../tests/ReleaseHub.IntegrationTests/TestIdentityProvider.cs) supplies local metadata and signs short-lived tokens with a fresh RSA key. Only the test host installs it. These tests leave tenant registration, consent, conditional access and real Microsoft sign-in for the manual checks above.
