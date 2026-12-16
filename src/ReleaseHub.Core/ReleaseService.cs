using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ReleaseHub;

public sealed record ReleaseActor(string Subject, string DisplayName);

public sealed class ReleaseService(IDbContextFactory<ReleaseDb> database, ErpClient erp, TimeProvider clock,
    ILogger<ReleaseService> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = JsonSerializerOptions.Web;

    public async Task<ReleaseDetails> ImportAsync(BomImport input, ReleaseActor actor, CancellationToken ct = default)
    {
        using var activity = ReleaseTelemetry.Activities.StartActivity("release.import");
        BomPlanner.Validate(input);
        var current = await erp.GetAssemblyAsync(input.AssemblyId, ct)
            ?? throw new ReleaseRuleException($"Assembly {input.AssemblyId} does not exist in the demo ERP.");
        var plan = BomPlanner.Plan(input, current);
        await using var db = await database.CreateDbContextAsync(ct);
        var release = new Release
        {
            Id = Guid.NewGuid(),
            ImportedBy = actor.DisplayName,
            ImportedBySubject = actor.Subject,
            AssemblyId = input.AssemblyId,
            Revision = input.Revision,
            PlanJson = JsonSerializer.Serialize(plan, JsonOptions),
            CreatedAt = clock.GetUtcNow()
        };
        db.Releases.Add(release);
        var imported = ReleaseEvent.Record(release.Id, release.CreatedAt, actor, "Imported");
        db.ReleaseEvents.Add(imported);
        await db.SaveChangesAsync(ct);
        activity?.SetTag("release.id", release.Id.ToString());
        ReleaseTelemetry.Imports.Add(1);
        logger.LogInformation("Imported release {ReleaseId} for review", release.Id);
        return Details(release, null, [], [imported.ToEntry()]);
    }

    public async Task<ReleaseDetails?> ApproveAsync(Guid id, ReleaseActor reviewer, CancellationToken ct = default)
    {
        using var activity = ReleaseTelemetry.Activities.StartActivity("release.approve", ActivityKind.Producer);
        activity?.SetTag("release.id", id.ToString());
        await using var db = await database.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var matches = await db.Releases.FromSql($"""SELECT * FROM releases WHERE "Id" = {id} FOR UPDATE""").ToListAsync(ct);
        var release = matches.SingleOrDefault();
        if (release is null)
            return null;

        // Check the locked row. Neither a client-supplied name nor a second role can authorize self-approval.
        if (ApprovalPolicy.Restriction(release.ImportedBySubject, reviewer) is { } reason)
            throw new ApprovalDeniedException(reason);

        var enqueue = release.ApprovedAt is null;
        if (enqueue)
        {
            var now = clock.GetUtcNow();
            release.ApprovedAt = now;
            release.ApprovedBy = reviewer.DisplayName;
            release.ApprovedBySubject = reviewer.Subject;
            db.ReleaseEvents.Add(ReleaseEvent.Record(id, now, reviewer, "Approved", "Queued for publication."));
            db.PublishJobs.Add(new PublishJob
            {
                ReleaseId = id,
                TraceParent = activity?.IdFormat == ActivityIdFormat.W3C ? activity.Id : null,
                State = PublishState.Pending,
                NextAttemptAt = now
            });
            await db.SaveChangesAsync(ct);
        }

        await tx.CommitAsync(ct);
        activity?.SetTag("publish.enqueued", enqueue);
        if (enqueue)
        {
            ReleaseTelemetry.Approvals.Add(1);
            logger.LogInformation("Approved release {ReleaseId} and queued publication", id);
        }
        return await GetAsync(id, ct);
    }

    public async Task<ReleaseDetails?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await database.CreateDbContextAsync(ct);
        // Read the status and attempts from the same database snapshot.
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var release = await db.Releases.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (release is null)
            return null;

        var job = await db.PublishJobs.AsNoTracking().SingleOrDefaultAsync(x => x.ReleaseId == id, ct);
        var attempts = await db.PublishAttempts.AsNoTracking().Where(x => x.ReleaseId == id)
            .OrderBy(x => x.Number).ToListAsync(ct);
        var audit = await db.ReleaseEvents.AsNoTracking().Where(x => x.ReleaseId == id)
            .OrderBy(x => x.Id).Select(x => new AuditEntry(x.Action, x.OccurredAt, x.ActorName, x.Detail))
            .ToListAsync(ct);
        await tx.CommitAsync(ct);
        return Details(release, job, attempts, audit);
    }

    public static PublishPlan ReadPlan(Release release) =>
        JsonSerializer.Deserialize<PublishPlan>(release.PlanJson, JsonOptions)!;

    private static ReleaseDetails Details(Release release, PublishJob? job, IReadOnlyList<PublishAttempt> attempts,
        IReadOnlyList<AuditEntry> audit) =>
        new(release.Id, release.AssemblyId, release.Revision, ReadPlan(release), release.CreatedAt,
            release.ApprovedBy, release.ApprovedAt, job?.State.ToString() ?? "In review",
            job?.ErpVersion, job?.Error, attempts, job?.ReconciledAt, release.ImportedBy, audit)
        { ImportedBySubject = release.ImportedBySubject };
}
