using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ReleaseHub.IntegrationTests;

[Collection("Release Hub")]
public sealed class OperationsTests : ReleaseIntegrationTest
{
    private static async Task<Guid> EnqueueAsync(HttpClient client, CancellationToken ct)
    {
        var release = await ImportAsync(client, BomPlanner.Read(DemoData.ImportJson), ct);
        using var approved = await client.PostAsync($"/api/releases/{release.Id}/approval", null, ct);
        Assert.Equal(HttpStatusCode.Accepted, approved.StatusCode);
        return release.Id;
    }

    [Fact]
    public async Task ConcurrentRecoveryHonorsBackoffAndNeverRepublishesAnUncertainDelivery()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new TestClock();
        using var erp = CreateErpApp(failFirstAck: true, recoveryDemo: true);
        using var web = CreateWebApp(erp, clock);
        using var client = web.CreateClient();
        var id = await EnqueueAsync(client, ct);
        var traffic = new ErpTraffic(erp.Server.CreateHandler());
        using var workerClient = new HttpClient(traffic) { BaseAddress = new Uri("http://localhost/") };
        using var erpApi = erp.CreateClient();
        var worker = CreateDispatcher(workerClient, web, clock);
        async Task<OperationRow> Attention() =>
            Assert.Single((await client.GetFromJsonAsync<OperationsSnapshot>("/api/operations", ct))!.Items);
        async Task<HttpStatusCode> Request(string action, int version)
        {
            using var response = await client.PostAsJsonAsync($"/api/operations/{id}/recovery",
                new RecoveryRequest(action, version, "  ERP available again  "), ct);
            return response.StatusCode;
        }

        const string retry = RecoveryRequest.RetryDelivery;
        const string check = RecoveryRequest.CheckReceipt;
        Assert.Equal(HttpStatusCode.Conflict, await Request(retry, 0));
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            Assert.True(await worker.DispatchNextAsync(ct));
            if (attempt < 5) clock.Advance(TimeSpan.FromSeconds(20));
        }

        Assert.Empty(await ReceiptsAsync(erpApi, ct));
        Assert.Equal("Failed", (await Attention()).Status);
        Assert.Null((await Attention()).AvailableAction);
        Assert.Equal(HttpStatusCode.Conflict, await Request(retry, 0));
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(retry, (await Attention()).AvailableAction);
        Assert.Equal(HttpStatusCode.Conflict, await Request(check, 0));
        var results = await Task.WhenAll(Request(retry, 0), Request(retry, 0));
        Assert.Equal(new[] { HttpStatusCode.Accepted, HttpStatusCode.Conflict }, results.Order());
        Assert.Equal(5, traffic.Writes);
        Assert.True(await worker.DispatchNextAsync(ct));
        var committed = Assert.Single(await ReceiptsAsync(erpApi, ct));
        Assert.Equal(id, committed.ReleaseId);
        Assert.Equal(6, traffic.Writes);

        // The worker can only read the receipt now. The mock hides it on the first lookup.
        Assert.True(await worker.DispatchNextAsync(ct));
        Assert.False(await worker.DispatchNextAsync(ct));
        var uncertain = await Attention();
        Assert.Equal("NeedsReconciliation", uncertain.Status);
        Assert.Equal(check, uncertain.AvailableAction);
        Assert.Equal(1, uncertain.RecoveryVersion);
        Assert.Equal(HttpStatusCode.Conflict, await Request(retry, 1));
        Assert.Equal(HttpStatusCode.Conflict, await Request(check, 0));
        Assert.Equal(HttpStatusCode.Accepted, await Request(check, 1));
        Assert.Equal(HttpStatusCode.Conflict, await Request(check, 1));
        Assert.True(await worker.DispatchNextAsync(ct));
        Assert.Equal(HttpStatusCode.Conflict, await Request(retry, 2));
        Assert.Equal(HttpStatusCode.Conflict, await Request(check, 2));
        Assert.False(await worker.DispatchNextAsync(ct));

        Assert.Equal(6, traffic.Writes);
        Assert.Equal(2, traffic.Lookups);
        Assert.Equal(committed, Assert.Single(await ReceiptsAsync(erpApi, ct)));
        var published = await StatusAsync(client, id, ct);
        Assert.Equal("Published", published.Status);
        Assert.Equal(6, published.Attempts.Count);
        var actions = published.Audit.Where(x => x.Actor == DemoData.Operator).ToArray();
        Assert.Equal(new[] { "Delivery retry requested", "Receipt check requested" }, actions.Select(x => x.Action));
        Assert.All(actions, x => Assert.Equal("ERP available again", x.Detail));
        Assert.Equal("Receipt recovered", published.Audit[^1].Action);
        Assert.Equal(committed.Version, published.ErpVersion);
    }

    [Fact]
    public async Task QueueSummariesStayConsistentAcrossFiltersAndPages()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new TestClock();
        using var erp = CreateErpApp(false);
        using var web = CreateWebApp(erp, clock);
        using var client = web.CreateClient();
        var ids = new List<Guid>();
        for (var i = 0; i < 14; i++)
            ids.Add(await EnqueueAsync(client, ct));
        var factory = web.Services.GetRequiredService<IDbContextFactory<ReleaseDb>>();
        await using var db = await factory.CreateDbContextAsync(ct);
        var jobs = await db.PublishJobs.ToDictionaryAsync(x => x.ReleaseId, ct);
        foreach (var id in ids.Take(10))
            jobs[id].State = PublishState.Failed;
        jobs[ids[10]].State = PublishState.NeedsReconciliation;
        jobs[ids[11]].State = PublishState.Published;
        jobs[ids[12]].State = PublishState.Publishing;
        await db.SaveChangesAsync(ct);
        async Task<OperationsSnapshot> Read(string query) =>
            (await client.GetFromJsonAsync<OperationsSnapshot>("/api/operations" + query, ct))!;
        var attention = await Read("");
        Assert.Equal((10, 1, 2, 1), (attention.Failed, attention.Reconciliation, attention.Active, attention.Published));
        Assert.Equal(11, attention.Total);
        Assert.Equal(2, attention.PageCount);
        var next = await Read("?page=2");
        Assert.Equal(ids.Take(11).OrderDescending(), attention.Items.Concat(next.Items).Select(x => x.ReleaseId));
        Assert.Equal(2, (await Read("?filter=active")).Items.Count);
        Assert.Equal(ids[11], Assert.Single((await Read("?filter=published")).Items).ReleaseId);
        Assert.Equal(ids[10], Assert.Single((await Read("?filter=reconciliation")).Items).ReleaseId);
        Assert.All((await Read("?filter=failed")).Items, item => Assert.Null(item.AvailableAction));
        foreach (var query in new[] { "?filter=unknown", "?page=0", "?page=2147483647" })
        {
            using var invalid = await client.GetAsync("/api/operations" + query, ct);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }
    }

    [Fact]
    public async Task MigrationKeepsLegacyFailuresClosedToManualDelivery()
    {
        var ct = TestContext.Current.CancellationToken;
        using var erp = CreateErpApp(false);
        using var web = CreateWebApp(erp, TimeProvider.System);
        using var client = web.CreateClient();
        var id = await EnqueueAsync(client, ct);
        var factory = web.Services.GetRequiredService<IDbContextFactory<ReleaseDb>>();
        await using var db = await factory.CreateDbContextAsync(ct);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261216013850_ApprovalWorkflow", ct);
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE publish_jobs SET "State" = 'Failed', "AttemptCount" = 5, "Error" = 'ERP returned HTTP 429.'
            """, ct);
        await migrator.MigrateAsync(cancellationToken: ct);
        var dashboard = await client.GetFromJsonAsync<OperationsSnapshot>("/api/operations", ct);
        var row = Assert.Single(dashboard!.Items);
        Assert.Equal(id, row.ReleaseId);
        Assert.Null(row.AvailableAction);
        Assert.Equal(5, row.Attempts);
        Assert.Equal(0, row.RecoveryVersion);
        using var rejected = await client.PostAsJsonAsync($"/api/operations/{id}/recovery",
            new RecoveryRequest(RecoveryRequest.RetryDelivery, 0, "Legacy error text"), ct);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Equal(2, await db.ReleaseEvents.CountAsync(ct));
    }

    [Fact]
    public async Task RecoveryRejectsInvalidRequestsAndNeverStealsAWorkerLease()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new TestClock();
        using var erp = CreateErpApp(false);
        using var web = CreateWebApp(erp, clock);
        using var client = web.CreateClient();
        var id = await EnqueueAsync(client, ct);
        var url = $"/api/operations/{id}/recovery";
        var request = new RecoveryRequest(RecoveryRequest.CheckReceipt, 0, "Inspect receipt");
        foreach (var invalid in new[] { request with { Reason = " " }, request with { Reason = new string('x', 241) },
                     request with { Action = "Publish" }, request with { Version = null } })
        {
            using var bad = await client.PostAsJsonAsync(url, invalid, ct);
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        }
        using var missing = await client.PostAsJsonAsync($"/api/operations/{Guid.NewGuid()}/recovery", request, ct);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        var factory = web.Services.GetRequiredService<IDbContextFactory<ReleaseDb>>();
        await using var db = await factory.CreateDbContextAsync(ct);
        var token = Guid.NewGuid();
        var job = await db.PublishJobs.SingleAsync(ct);
        job.State = PublishState.NeedsReconciliation;
        job.LeaseToken = token;
        job.LeaseUntil = job.NextAttemptAt = clock.GetUtcNow().AddMinutes(1);
        await db.SaveChangesAsync(ct);
        using var denied = await client.PostAsJsonAsync(url, request, ct);
        Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
        await db.Entry(job).ReloadAsync(ct);
        Assert.Equal(token, job.LeaseToken);
        Assert.Equal(0, job.RecoveryVersion);
        Assert.Equal(2, await db.ReleaseEvents.CountAsync(ct));
    }

    private sealed class ErpTraffic(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public int Writes { get; private set; }
        public int Lookups { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Post) Writes++;
            else Lookups++;
            return base.SendAsync(request, ct);
        }
    }
}
