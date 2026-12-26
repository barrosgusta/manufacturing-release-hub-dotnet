using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace ReleaseHub.IntegrationTests;

[Collection("Release Hub")]
public sealed class WorkflowTests : ReleaseIntegrationTest
{
    private sealed class FrozenClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;
    }

    [Fact]
    public async Task PortalDistinguishesNewImportsFromMissingAndReviewableReleases()
    {
        var ct = TestContext.Current.CancellationToken;
        using var erp = CreateErpApp(false);
        using var web = CreateWebApp(erp, TimeProvider.System);
        using var client = web.CreateClient();

        var start = await client.GetStringAsync("/", ct);
        Assert.Contains("Load sample", start);
        Assert.Contains("FRAME-01", start);
        Assert.Contains("Preview changes", start);
        Assert.DoesNotContain("Approve and publish", start);

        var missing = await client.GetStringAsync($"/?release={Guid.NewGuid()}", ct);
        Assert.Contains("Release unavailable", missing);
        Assert.Contains("Return to the inbox", missing);
        Assert.DoesNotContain("Preview changes", missing);

        var release = await ImportAsync(client, BomPlanner.Read(DemoData.ImportJson), ct);
        var review = await client.GetStringAsync($"/?release={release.Id}", ct);
        Assert.Contains("ERP qty", review);
        Assert.Contains("New qty", review);
        Assert.Contains("Maintained in ERP", review);
        Assert.Contains("Approve and publish", review);
        Assert.DoesNotContain("Publish history", review);
    }

    [Fact]
    public async Task InboxFiltersPagesWithTiedTimestampsAndMovesApprovedItemsToHistory()
    {
        var ct = TestContext.Current.CancellationToken;
        using var erp = CreateErpApp(false);
        using var web = CreateWebApp(erp, new FrozenClock());
        using var client = web.CreateClient();
        var input = BomPlanner.Read(DemoData.ImportJson);
        var ids = new List<Guid>();
        for (var i = 0; i < 12; i++)
            ids.Add((await ImportAsync(client, input with { Revision = $"R_{i:D2}" }, ct)).Id);
        await ImportAsync(client, input with { Revision = "RA01" }, ct);

        async Task<ReleasePage> Search(string query) =>
            (await client.GetFromJsonAsync<ReleasePage>("/api/releases?" + query, ct))!;
        var first = await Search("status=Ready&q=r_");
        var next = await Search("status=Ready&q=r_&page=2");
        Assert.Equal(12, first.Total);
        Assert.Equal(10, first.Items.Count);
        Assert.Equal(2, next.Items.Count);
        Assert.Equal(ids.OrderDescending(), first.Items.Concat(next.Items).Select(x => x.Id));
        Assert.Equal(13, (await Search("q=frame-01&status=InReview")).Total);
        Assert.Empty((await Search("q=missing")).Items);

        using var approved = await client.PostAsync($"/api/releases/{ids[0]}/approval", null, ct);
        Assert.Equal(HttpStatusCode.Accepted, approved.StatusCode);
        Assert.Equal(12, (await Search("status=Ready")).Total);
        var queued = Assert.Single((await Search("status=Pending")).Items);
        Assert.Equal(ids[0], queued.Id);
        Assert.Equal(DemoData.Reviewer, queued.ApprovedBy);
        foreach (var query in new[] { "page=0", "page=2147483647", "status=5", "status=Unknown", "q=" + new string('x', 51) })
        {
            using var bad = await client.GetAsync("/api/releases?" + query, ct);
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        }
    }

    [Fact]
    public async Task MissingImporterCannotEnterTheApprovalQueue()
    {
        var ct = TestContext.Current.CancellationToken;
        using var erp = CreateErpApp(false);
        using var web = CreateWebApp(erp, TimeProvider.System);
        using var client = web.CreateClient();
        var release = await ImportAsync(client, BomPlanner.Read(DemoData.ImportJson), ct);
        var factory = web.Services.GetRequiredService<IDbContextFactory<ReleaseDb>>();
        await using var db = await factory.CreateDbContextAsync(ct);
        var original = await db.Releases.SingleAsync(ct);
        var legacy = new Release
        {
            Id = Guid.NewGuid(),
            PlanJson = original.PlanJson,
            AssemblyId = original.AssemblyId,
            Revision = "Legacy",
            CreatedAt = original.CreatedAt
        };
        db.Releases.Add(legacy);
        await db.SaveChangesAsync(ct);
        var queue = await client.GetFromJsonAsync<ReleasePage>("/api/releases?status=Ready", ct);
        Assert.Equal(release.Id, Assert.Single(queue!.Items).Id);
        using var denied = await client.PostAsync($"/api/releases/{legacy.Id}/approval", null, ct);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Contains("original importer is unknown", await denied.Content.ReadAsStringAsync(ct));
        Assert.Empty((await StatusAsync(client, legacy.Id, ct)).Audit);
        Assert.Empty(await db.PublishJobs.ToListAsync(ct));
    }

    [Fact]
    public async Task UpgradePreservesPastApprovalsWithoutInventingReviewHistory()
    {
        var ct = TestContext.Current.CancellationToken;
        using var erp = CreateErpApp(false);
        using var web = CreateWebApp(erp, TimeProvider.System);
        using var client = web.CreateClient();
        var factory = web.Services.GetRequiredService<IDbContextFactory<ReleaseDb>>();
        await using var db = await factory.CreateDbContextAsync(ct);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261213073418_RecordReleaseActors", ct);
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO releases ("Id", "PlanJson", "AssemblyId", "Revision", "CreatedAt", "ApprovedBy", "ApprovedAt",
                "ImportedBySubject", "ApprovedBySubject")
            VALUES (gen_random_uuid(), jsonb_build_object(), 'FRAME-01', 'R1', now(), 'Legacy', now(), NULL, NULL),
                   (gen_random_uuid(), jsonb_build_object(), 'FRAME-01', 'R2', now(), 'Morgan Demo', now(), 'demo:morgan', 'demo:morgan')
            """, ct);
        await migrator.MigrateAsync(cancellationToken: ct);
        var rows = await db.Releases.AsNoTracking().OrderBy(x => x.Revision).ToListAsync(ct);
        Assert.Equal(new[] { "Legacy", "Morgan Demo" }, rows.Select(x => x.ApprovedBy));
        Assert.All(rows, row => Assert.Null(row.ImportedBy));
        Assert.Empty(await db.ReleaseEvents.ToListAsync(ct));
    }

    [Fact]
    public async Task FailedAuditWriteRollsBackApprovalAndPublishJobTogether()
    {
        var ct = TestContext.Current.CancellationToken;
        using var erp = CreateErpApp(false);
        using var web = CreateWebApp(erp, TimeProvider.System, SuppressExpectedDatabaseErrors);
        using var client = web.CreateClient();
        var release = await ImportAsync(client, BomPlanner.Read(DemoData.ImportJson), ct);
        await using var scope = web.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReleaseDb>();
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE release_events ADD CONSTRAINT test_audit_failure CHECK ("Action" <> 'Approved')
            """, ct);
        var service = scope.ServiceProvider.GetRequiredService<ReleaseService>();
        var error = await Assert.ThrowsAsync<DbUpdateException>(() =>
            service.ApproveAsync(release.Id, new ReleaseActor("test:reviewer", "Reviewer"), ct));
        Assert.Equal("test_audit_failure", Assert.IsType<PostgresException>(error.InnerException).ConstraintName);
        Assert.Null((await db.Releases.SingleAsync(ct)).ApprovedAt);
        Assert.Empty(await db.PublishJobs.ToListAsync(ct));
        Assert.Equal("Imported", (await db.ReleaseEvents.SingleAsync(ct)).Action);
    }

    [Fact]
    public async Task PostgreSqlRejectsSelfApprovalAndChangesToAuditHistory()
    {
        var ct = TestContext.Current.CancellationToken;
        using var erp = CreateErpApp(false);
        using var web = CreateWebApp(erp, TimeProvider.System, SuppressExpectedDatabaseErrors);
        using var client = web.CreateClient();
        var release = await ImportAsync(client, BomPlanner.Read(DemoData.ImportJson), ct);
        var factory = web.Services.GetRequiredService<IDbContextFactory<ReleaseDb>>();
        await using var db = await factory.CreateDbContextAsync(ct);
        var denied = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync(
            """UPDATE releases SET "ApprovedAt" = now(), "ApprovedBySubject" = "ImportedBySubject" """, ct));
        Assert.Equal("ck_separate_reviewer", denied.ConstraintName);
        foreach (var sql in new[] { """UPDATE release_events SET "Action" = 'Changed'""", "DELETE FROM release_events", "TRUNCATE release_events" })
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync(sql, ct));
            Assert.Equal("Release events are append-only", error.MessageText);
        }
        Assert.Equal("Imported", Assert.Single((await StatusAsync(client, release.Id, ct)).Audit).Action);
    }

    private static void SuppressExpectedDatabaseErrors(IWebHostBuilder host) =>
        host.ConfigureLogging(logs => logs.ClearProviders());
}
