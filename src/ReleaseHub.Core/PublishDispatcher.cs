using Microsoft.EntityFrameworkCore;

namespace ReleaseHub;

public sealed class PublishDispatcher(IDbContextFactory<ReleaseDb> database, ErpClient erp, TimeProvider clock)
{
    private const int MaxAttempts = 5;

    public async Task<bool> DispatchNextAsync(CancellationToken ct = default)
    {
        var claim = await ClaimAsync(ct);
        if (claim is null)
            return false;

        var result = await erp.PublishAsync(claim.AssemblyId, claim.Request, clock.GetUtcNow(), ct);
        await CompleteAsync(claim, result, ct);
        return true;
    }

    private async Task<Claim?> ClaimAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await using var db = await database.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var candidates = await db.PublishJobs.FromSql($"""
            SELECT * FROM publish_jobs
            WHERE ("State" = 'Pending' AND "NextAttemptAt" <= {now})
               OR ("State" = 'Publishing' AND "LeaseUntil" <= {now})
            ORDER BY "NextAttemptAt", "ReleaseId"
            LIMIT 1 FOR UPDATE SKIP LOCKED
            """).ToListAsync(ct);
        var job = candidates.SingleOrDefault();
        if (job is null)
            return null;

        if (job.State == PublishState.Publishing)
        {
            var expired = await db.PublishAttempts.FindAsync([job.ReleaseId, job.AttemptCount], ct);
            if (expired is not null)
            {
                expired.Outcome = "Lease expired";
                expired.Detail = "The worker stopped before recording an ERP acknowledgement.";
                expired.FinishedAt = now;
            }

            if (job.AttemptCount >= MaxAttempts)
            {
                job.State = PublishState.Failed;
                job.Error = "The final delivery lease expired. Check the ERP before publishing again.";
                job.LeaseToken = null;
                job.LeaseUntil = null;
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return null;
            }
        }

        var release = await db.Releases.SingleAsync(x => x.Id == job.ReleaseId, ct);
        var plan = ReleaseService.ReadPlan(release);
        var token = Guid.NewGuid();
        job.State = PublishState.Publishing;
        job.LeaseToken = token;
        job.LeaseUntil = now.AddSeconds(30);
        job.AttemptCount++;
        db.PublishAttempts.Add(new PublishAttempt { ReleaseId = release.Id, Number = job.AttemptCount, StartedAt = now });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return new Claim(release.AssemblyId, token, job.AttemptCount,
            new ErpPublishRequest(release.Id, release.Revision, plan.ExpectedVersion, plan.Lines));
    }

    private async Task CompleteAsync(Claim claim, ErpPublishResult result, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var id = claim.Request.ReleaseId;
        await using var db = await database.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var matches = await db.PublishJobs.FromSql($"""
            SELECT * FROM publish_jobs WHERE "ReleaseId" = {id} FOR UPDATE
            """).ToListAsync(ct);
        var job = matches.Single();
        if (job.LeaseToken != claim.Token)
            return;

        var attempt = (await db.PublishAttempts.FindAsync([id, claim.Number], ct))!;
        job.LeaseToken = null;
        job.LeaseUntil = null;
        job.Error = result.Error;
        attempt.Detail = result.Error;
        attempt.FinishedAt = now;

        if (result.Receipt is not null)
        {
            job.State = PublishState.Published;
            job.ErpVersion = result.Receipt.Version;
            attempt.Outcome = "Published";
        }
        else if (result.CanRetry && claim.Number < MaxAttempts)
        {
            var backoff = TimeSpan.FromSeconds(Math.Pow(2, claim.Number));
            var delay = result.RetryAfter is { } retryAfter && retryAfter > backoff ? retryAfter : backoff;
            job.State = PublishState.Pending;
            job.NextAttemptAt = now + delay;
            attempt.Outcome = "Retry scheduled";
        }
        else
        {
            job.State = PublishState.Failed;
            attempt.Outcome = "Failed";
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private sealed record Claim(string AssemblyId, Guid Token, int Number, ErpPublishRequest Request);
}
