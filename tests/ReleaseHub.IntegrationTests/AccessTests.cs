using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ReleaseHub.Web.Security;
using Xunit;
using static ReleaseHub.IntegrationTests.TestIdentityProvider;

namespace ReleaseHub.IntegrationTests;

[Collection("Release Hub")]
public sealed class AccessTests : ReleaseIntegrationTest
{
    private static HttpClient Client(WebApplicationFactory<WebEntryPoint> web) =>
        web.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost:7188"),
            AllowAutoRedirect = false
        });

    [Fact]
    public async Task EntraUsesOnlyTheTrustedIngressSchemeForRedirects()
    {
        var ct = TestContext.Current.CancellationToken;
        using var provider = new TestIdentityProvider();
        using var erp = CreateErpApp(false);
        using var web = CreateWebApp(erp, TimeProvider.System, builder =>
        {
            provider.Configure(builder);
            builder.UseSetting("Ingress:TrustedSubnet", "10.42.0.0/23");
        });

        async Task<HttpResponse> Request(string peer, string scheme)
        {
            var result = await web.Server.SendAsync(context =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
                context.Request.Host = new("portal.example.test");
                context.Request.Scheme = "http";
                context.Request.Method = "GET";
                context.Request.Path = "/";
                context.Request.Headers["X-Forwarded-Proto"] = scheme;
                context.Request.Headers["X-Forwarded-Host"] = "other.example.test";
            }, ct);
            return result.Response;
        }

        Assert.Equal(400, (await Request("10.42.2.1", "https")).StatusCode);
        Assert.Equal(400, (await Request("127.0.0.1", "https")).StatusCode);
        Assert.Equal(400, (await Request("10.42.0.5", "https, http")).StatusCode);
        var response = await Request("10.42.1.5", "https");
        Assert.Equal(302, response.StatusCode);
        var redirect = new Uri(response.Headers.Location.ToString());
        Assert.Equal("https://portal.example.test/signin-oidc", QueryHelpers.ParseQuery(redirect.Query)["redirect_uri"]);
    }

    [Fact]
    public async Task ApiRejectsInvalidTokensMissingDelegationAndUnassignedUsers()
    {
        var ct = TestContext.Current.CancellationToken;
        using var provider = new TestIdentityProvider();
        using var other = new TestIdentityProvider();
        using var erp = CreateErpApp(false);
        using var web = CreateWebApp(erp, TimeProvider.System, provider.Configure);
        using var client = Client(web);
        Assert.Equal("Healthy", await client.GetStringAsync("/health", ct));
        var path = $"/api/releases/{Guid.NewGuid()}";
        Assert.Equal("Healthy", await client.GetStringAsync("http://localhost/health", ct));
        foreach (var route in new[] { "/", path, "/signin-oidc", "/release-hub.css" })
        {
            using var insecure = await client.GetAsync("http://localhost" + route, ct);
            Assert.Equal(HttpStatusCode.BadRequest, insecure.StatusCode);
        }
        using var anonymous = await client.GetAsync(path, ct);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Null(anonymous.Headers.Location);

        foreach (var token in new[]
        {
            other.Token(ReleaseAccess.Viewer),
            provider.Token(ReleaseAccess.Viewer, audience: Portal),
            provider.Token(ReleaseAccess.Viewer, issuer: "https://issuer.test/other"),
            provider.Token(ReleaseAccess.Viewer, tenant: Guid.NewGuid().ToString()),
            provider.Token(ReleaseAccess.Viewer, user: ""),
            provider.Token(ReleaseAccess.Viewer, expired: true)
        })
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await client.GetAsync(path, ct);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        foreach (var token in new[]
        {
            provider.Token(ReleaseAccess.Approver, scope: null),
            provider.Token(ReleaseAccess.Importer, scope: "not_access_as_user"),
            provider.Token("NotAssigned")
        })
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await client.GetAsync(path, ct);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
    }

    [Fact]
    public async Task PortalRejectsForeignTenantsAndExplainsMissingRoles()
    {
        var ct = TestContext.Current.CancellationToken;
        using var provider = new TestIdentityProvider();
        using var erp = CreateErpApp(false);
        using var web = CreateWebApp(erp, TimeProvider.System, provider.Configure);
        using var browser = Client(web);

        using var first = await browser.GetAsync("/", ct);
        var foreign = provider.Callback(first.Headers.Location!, ReleaseAccess.Approver, Guid.NewGuid().ToString());
        using var failed = await browser.PostAsync("/signin-oidc", foreign, ct);
        Assert.Equal("/sign-in-failed", failed.Headers.Location?.OriginalString);
        Assert.Contains("Sign-in failed", await browser.GetStringAsync("/sign-in-failed", ct));

        using var second = await browser.GetAsync("/", ct);
        Assert.Equal("issuer.test", second.Headers.Location?.Host);
        using var callback = await browser.PostAsync("/signin-oidc", provider.Callback(second.Headers.Location!, null), ct);
        Assert.Equal("/", callback.Headers.Location?.OriginalString);
        using var denied = await browser.GetAsync("/", ct);
        Assert.Equal("/access-denied", denied.Headers.Location?.AbsolutePath);
        var html = await browser.GetStringAsync(denied.Headers.Location, ct);
        Assert.Contains("Access required", html);
        Assert.DoesNotContain("Load sample", html);
        Assert.Contains("Return to the portal", await browser.GetStringAsync("/signed-out", ct));
    }

    [Fact]
    public async Task DualRoleUserCannotApproveOwnImportAcrossApiAndPortal()
    {
        var ct = TestContext.Current.CancellationToken;
        using var provider = new TestIdentityProvider();
        using var erp = CreateErpApp(false);
        using var web = CreateWebApp(erp, TimeProvider.System, provider.Configure);
        using var client = Client(web);
        var input = BomPlanner.Read(DemoData.ImportJson);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            provider.Token(ReleaseAccess.Importer, Reviewer, additionalRole: ReleaseAccess.Approver));
        var own = await ImportAsync(client, input, ct);
        using var denied = await client.PostAsJsonAsync($"/api/releases/{own.Id}/approval",
            new { approvedBy = "Another reviewer" }, ct);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Empty((await client.GetFromJsonAsync<ReleasePage>("/api/releases?status=Ready", ct))!.Items);
        Assert.Null((await StatusAsync(client, own.Id, ct)).ApprovedAt);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", provider.Token(ReleaseAccess.Importer));
        var other = await ImportAsync(client, input with { Revision = "Other" }, ct);
        using var forbiddenQueue = await client.GetAsync("/api/releases?status=Ready", ct);
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenQueue.StatusCode);
        var history = await client.GetStringAsync("/api/releases", ct);
        Assert.Contains(own.Id.ToString(), history);
        Assert.Contains(other.Id.ToString(), history);
        Assert.DoesNotContain(Reviewer, history);
        Assert.DoesNotContain(Engineer, history);
        Assert.DoesNotContain("plan", history);
        Assert.DoesNotContain(Reviewer, await client.GetStringAsync($"/api/releases/{own.Id}", ct));

        using var browser = Client(web);
        using var challenge = await browser.GetAsync("/", ct);
        using var callback = await browser.PostAsync("/signin-oidc",
            provider.Callback(challenge.Headers.Location!, ReleaseAccess.Approver), ct);
        var inbox = await browser.GetStringAsync("/", ct);
        Assert.Contains(other.Id.ToString(), inbox);
        Assert.DoesNotContain(own.Id.ToString(), inbox);
        var html = await browser.GetStringAsync($"/?release={own.Id}", ct);
        Assert.Contains("Another approver must review it", html);
        Assert.DoesNotContain("Approve and publish", html);
        var database = web.Services.GetRequiredService<IDbContextFactory<ReleaseDb>>();
        await using var db = await database.CreateDbContextAsync(ct);
        Assert.Empty(await db.PublishJobs.ToListAsync(ct));
        Assert.Equal("Imported", (await db.ReleaseEvents.SingleAsync(x => x.ReleaseId == own.Id, ct)).Action);
    }

    [Fact]
    public async Task ConcurrentReviewersProduceOneMatchingApprovalAndJob()
    {
        var ct = TestContext.Current.CancellationToken;
        using var provider = new TestIdentityProvider();
        using var erp = CreateErpApp(false);
        using var web = CreateWebApp(erp, TimeProvider.System, provider.Configure);
        using var client = Client(web);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", provider.Token(ReleaseAccess.Importer));
        var release = await ImportAsync(client, BomPlanner.Read(DemoData.ImportJson), ct);

        async Task ApproveAs(string subject)
        {
            using var reviewer = Client(web);
            reviewer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
                provider.Token(ReleaseAccess.Approver, subject));
            using var response = await reviewer.PostAsync($"/api/releases/{release.Id}/approval", null, ct);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }
        var second = Guid.NewGuid().ToString();
        await Task.WhenAll(ApproveAs(Reviewer), ApproveAs(second));
        var factory = web.Services.GetRequiredService<IDbContextFactory<ReleaseDb>>();
        await using var db = await factory.CreateDbContextAsync(ct);
        var saved = await db.Releases.SingleAsync(ct);
        var entry = await db.ReleaseEvents.SingleAsync(e => e.Action == "Approved", ct);
        Assert.Contains(saved.ApprovedBySubject, new[] { $"{Tenant}/{Reviewer}", $"{Tenant}/{second}" });
        Assert.Equal(saved.ApprovedBySubject, entry.ActorSubject);
        Assert.Equal(saved.ApprovedAt, entry.OccurredAt);
        Assert.Equal(saved.Id, (await db.PublishJobs.SingleAsync(ct)).ReleaseId);
    }

    [Fact]
    public async Task RoleBoundariesAndFirstApproverIdentitySurviveRepeatedApproval()
    {
        var ct = TestContext.Current.CancellationToken;
        using var provider = new TestIdentityProvider();
        using var erp = CreateErpApp(false);
        using var web = CreateWebApp(erp, TimeProvider.System, provider.Configure);
        using var client = Client(web);
        void As(string role, string user = Engineer) => client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", provider.Token(role, user, "profile access_as_user"));
        var input = BomPlanner.Read(DemoData.ImportJson);
        As(ReleaseAccess.Importer);
        var release = await ImportAsync(client, input, ct);
        var approval = $"/api/releases/{release.Id}/approval";
        using var notApprover = await client.PostAsync(approval, null, ct);
        Assert.Equal(HttpStatusCode.Forbidden, notApprover.StatusCode);

        As(ReleaseAccess.Viewer);
        Assert.Equal("In review", (await StatusAsync(client, release.Id, ct)).Status);
        using var cannotApprove = await client.PostAsync(approval, null, ct);
        Assert.Equal(HttpStatusCode.Forbidden, cannotApprove.StatusCode);
        using var cannotImport = await client.PostAsJsonAsync("/api/releases", input, ct);
        Assert.Equal(HttpStatusCode.Forbidden, cannotImport.StatusCode);

        As(ReleaseAccess.Approver, Reviewer);
        using var notImporter = await client.PostAsJsonAsync("/api/releases", input, ct);
        Assert.Equal(HttpStatusCode.Forbidden, notImporter.StatusCode);
        Assert.Null((await StatusAsync(client, release.Id, ct)).ApprovedAt);
        using var approved = await client.PostAsJsonAsync(approval, new { approvedBy = "Impersonated" }, ct);
        Assert.Equal(HttpStatusCode.Accepted, approved.StatusCode);
        As(ReleaseAccess.Approver, Guid.NewGuid().ToString());
        using var duplicate = await client.PostAsync(approval, null, ct);
        Assert.Equal(HttpStatusCode.Accepted, duplicate.StatusCode);

        var database = web.Services.GetRequiredService<IDbContextFactory<ReleaseDb>>();
        await using var db = await database.CreateDbContextAsync(ct);
        var saved = await db.Releases.SingleAsync(ct);
        Assert.Equal($"{Tenant}/{Engineer}", saved.ImportedBySubject);
        Assert.Equal($"{Tenant}/{Reviewer}", saved.ApprovedBySubject);
        Assert.Equal("Test Reviewer", saved.ApprovedBy);
        Assert.Equal(release.Id, (await db.PublishJobs.SingleAsync(ct)).ReleaseId);
    }

    [Fact]
    public async Task PortalValidatesTheCodeFlowAndKeepsItsCookieOutOfTheApi()
    {
        var ct = TestContext.Current.CancellationToken;
        using var provider = new TestIdentityProvider();
        using var erp = CreateErpApp(false);
        using var web = CreateWebApp(erp, TimeProvider.System, provider.Configure);
        using var api = Client(web);
        api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", provider.Token(ReleaseAccess.Importer));
        var release = await ImportAsync(api, BomPlanner.Read(DemoData.ImportJson), ct);
        var path = $"/?release={release.Id}";

        foreach (var role in new[] { ReleaseAccess.Viewer, ReleaseAccess.Importer, ReleaseAccess.Approver, ReleaseAccess.Operator })
        {
            using var browser = Client(web);
            using var challenge = await browser.GetAsync(path, ct);
            Assert.Equal(HttpStatusCode.Redirect, challenge.StatusCode);
            var location = Assert.IsType<Uri>(challenge.Headers.Location);
            var query = QueryHelpers.ParseQuery(location.Query);
            Assert.Equal(Portal, query["client_id"].ToString());
            Assert.Equal("code", query["response_type"].ToString());
            Assert.Equal("S256", query["code_challenge_method"].ToString());
            Assert.Equal("https://localhost:7188/signin-oidc", query["redirect_uri"].ToString());
            using var callback = await browser.PostAsync("/signin-oidc", provider.Callback(location, role), ct);
            Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
            Assert.Equal(path, callback.Headers.Location?.OriginalString);
            var html = await browser.GetStringAsync(path, ct);
            Assert.Contains("FRAME-01", html);
            Assert.Contains("Test Reviewer", html);
            Assert.Equal(role == ReleaseAccess.Approver, html.Contains("Approve and publish", StringComparison.Ordinal));
            Assert.Equal(role == ReleaseAccess.Importer, html.Contains("New import", StringComparison.Ordinal));
            using var noBearer = await browser.PostAsync($"/api/releases/{release.Id}/approval", null, ct);
            Assert.Equal(HttpStatusCode.Unauthorized, noBearer.StatusCode);
            using var forgedLogout = await browser.PostAsync("/auth/logout", new FormUrlEncodedContent([]), ct);
            Assert.Equal(HttpStatusCode.BadRequest, forgedLogout.StatusCode);
            var token = Regex.Match(html, "name=\\\"__RequestVerificationToken\\\"[^>]*value=\\\"([^\\\"]+)").Groups[1].Value;
            Assert.NotEmpty(token);
            using var logout = await browser.PostAsync("/auth/logout", new FormUrlEncodedContent(
                new Dictionary<string, string> { ["__RequestVerificationToken"] = token }), ct);
            Assert.Equal(HttpStatusCode.Redirect, logout.StatusCode);
            Assert.Equal("/logout", logout.Headers.Location?.AbsolutePath);
            using var after = await browser.GetAsync(path, ct);
            Assert.Equal(HttpStatusCode.Redirect, after.StatusCode);
        }
    }

    [Fact]
    public async Task OnlyAnOperatorCanRequestRecoveryAndTheServerRecordsTheirIdentity()
    {
        var ct = TestContext.Current.CancellationToken;
        using var provider = new TestIdentityProvider();
        using var erp = CreateErpApp(false);
        using var web = CreateWebApp(erp, TimeProvider.System, provider.Configure);
        using var client = Client(web);
        void As(string role, string user, string? scope = "access_as_user") =>
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
                provider.Token(role, user, scope));
        As(ReleaseAccess.Importer, Engineer);
        var input = BomPlanner.Read(DemoData.ImportJson);
        var release = await ImportAsync(client, input, ct);
        As(ReleaseAccess.Approver, Reviewer);
        var approvalUrl = $"/api/releases/{release.Id}/approval";
        using var approved = await client.PostAsync(approvalUrl, null, ct);
        Assert.Equal(HttpStatusCode.Accepted, approved.StatusCode);
        var factory = web.Services.GetRequiredService<IDbContextFactory<ReleaseDb>>();
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.PublishJobs.ExecuteUpdateAsync(update => update
            .SetProperty(job => job.State, PublishState.NeedsReconciliation)
            .SetProperty(job => job.HasUnconfirmedDelivery, true)
            .SetProperty(job => job.NextAttemptAt, DateTimeOffset.UtcNow.AddMinutes(5)), ct);
        var url = $"/api/operations/{release.Id}/recovery";
        var request = new { action = "CheckReceipt", version = 0, reason = "Check after outage", actor = "Forged" };
        foreach (var role in new[] { ReleaseAccess.Viewer, ReleaseAccess.Importer, ReleaseAccess.Approver, ReleaseAccess.Operator })
        {
            using var browser = Client(web);
            using var challenge = await browser.GetAsync("/operations", ct);
            using var callback = await browser.PostAsync("/signin-oidc", provider.Callback(challenge.Headers.Location!, role), ct);
            var page = await browser.GetStringAsync("/operations", ct);
            Assert.Contains("FRAME-01", page);
            Assert.Equal(role == ReleaseAccess.Operator, page.Contains("Check receipt", StringComparison.Ordinal));
            using var fromCookie = await browser.PostAsJsonAsync(url, request, ct);
            Assert.Equal(HttpStatusCode.Unauthorized, fromCookie.StatusCode);
            if (role == ReleaseAccess.Operator) continue;
            As(role, Engineer);
            Assert.Contains("FRAME-01", await client.GetStringAsync("/api/operations", ct));
            using var denied = await client.PostAsJsonAsync(url, request, ct);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }
        var subject = Guid.NewGuid().ToString();
        As(ReleaseAccess.Operator, subject, scope: null);
        using var noScope = await client.PostAsJsonAsync(url, request, ct);
        Assert.Equal(HttpStatusCode.Forbidden, noScope.StatusCode);
        As(ReleaseAccess.Operator, subject);
        using var cannotApprove = await client.PostAsync(approvalUrl, null, ct);
        using var cannotImport = await client.PostAsJsonAsync("/api/releases", input, ct);
        Assert.Equal(HttpStatusCode.Forbidden, cannotApprove.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, cannotImport.StatusCode);
        using var queued = await client.PostAsJsonAsync(url, request, ct);
        Assert.Equal(HttpStatusCode.Accepted, queued.StatusCode);
        var entry = await db.ReleaseEvents.SingleAsync(e => e.Action == "Receipt check requested", ct);
        Assert.Equal($"{Tenant}/{subject}", entry.ActorSubject);
        Assert.Equal("Test Engineer", entry.ActorName);
        Assert.Equal(request.reason, entry.Detail);
    }

    [Fact]
    public async Task DemoOnlyAuthenticatesLoopbackRequests()
    {
        var ct = TestContext.Current.CancellationToken;
        using var erp = CreateErpApp(false);
        using var web = CreateWebApp(erp, TimeProvider.System);
        using var client = Client(web);
        client.DefaultRequestHeaders.Add("Origin", "https://example.test");
        using var crossOrigin = await client.PostAsync($"/api/releases/{Guid.NewGuid()}/approval", null, ct);
        Assert.Equal(HttpStatusCode.Unauthorized, crossOrigin.StatusCode);
        client.DefaultRequestHeaders.Remove("Origin");
        client.DefaultRequestHeaders.Host = "example.test";
        using var foreignHost = await client.GetAsync("/api/demo/bom", ct);
        Assert.Equal(HttpStatusCode.Unauthorized, foreignHost.StatusCode);
        var remote = await web.Server.SendAsync(context =>
        {
            context.Request.Host = new("localhost");
            context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.10");
            context.Request.Path = "/api/demo/bom";
            context.Request.Method = "GET";
        }, ct);
        Assert.Equal(401, remote.Response.StatusCode);
    }
}
