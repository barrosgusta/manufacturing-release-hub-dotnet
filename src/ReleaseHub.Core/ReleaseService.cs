using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace ReleaseHub;

public sealed class ReleaseService(IDbContextFactory<ReleaseDb> database, ErpClient erp, TimeProvider clock)
{
    private static readonly JsonSerializerOptions JsonOptions = JsonSerializerOptions.Web;

    public async Task<ReleaseDetails> ImportAsync(BomImport input, CancellationToken ct = default)
    {
        BomPlanner.Validate(input);
        var current = await erp.GetAssemblyAsync(input.AssemblyId, ct)
            ?? throw new ReleaseRuleException($"Assembly {input.AssemblyId} does not exist in the demo ERP.");
        var plan = BomPlanner.Plan(input, current);
        await using var db = await database.CreateDbContextAsync(ct);
        var release = new Release
        {
            Id = Guid.NewGuid(),
            AssemblyId = input.AssemblyId,
            Revision = input.Revision,
            PlanJson = JsonSerializer.Serialize(plan, JsonOptions),
            CreatedAt = clock.GetUtcNow()
        };
        db.Releases.Add(release);
        await db.SaveChangesAsync(ct);
        return Details(release, null, []);
    }

    public async Task<ReleaseDetails?> ApproveAsync(Guid id, string reviewer, CancellationToken ct = default)
    {
        await using var db = await database.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var matches = await db.Releases.FromSql($"""SELECT * FROM releases WHERE "Id" = {id} FOR UPDATE""").ToListAsync(ct);
        var release = matches.SingleOrDefault();
        if (release is null)
            return null;

        if (release.ApprovedAt is null)
        {
            var now = clock.GetUtcNow();
            release.ApprovedAt = now;
            release.ApprovedBy = reviewer;
            db.PublishJobs.Add(new PublishJob
            {
                ReleaseId = id,
                State = PublishState.Pending,
                NextAttemptAt = now
            });
            await db.SaveChangesAsync(ct);
        }

        await tx.CommitAsync(ct);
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
        await tx.CommitAsync(ct);
        return Details(release, job, attempts);
    }

    public static PublishPlan ReadPlan(Release release) =>
        JsonSerializer.Deserialize<PublishPlan>(release.PlanJson, JsonOptions)!;

    private static ReleaseDetails Details(Release release, PublishJob? job, IReadOnlyList<PublishAttempt> attempts) =>
        new(release.Id, release.AssemblyId, release.Revision, ReadPlan(release), release.CreatedAt,
            release.ApprovedBy, release.ApprovedAt, job?.State.ToString() ?? "In review",
            job?.ErpVersion, job?.Error, attempts, job?.ReconciledAt);
}
