using Microsoft.EntityFrameworkCore;

namespace ReleaseHub;

public sealed class PublishDispatcher(IDbContextFactory<ReleaseDb> database, ErpClient erp, TimeProvider clock)
{
    private const int MaxAttempts = 5;
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ReceiptCheckInterval = TimeSpan.FromSeconds(30);

    public async Task<bool> DispatchNextAsync(CancellationToken ct = default)
    {
        var claim = await ClaimAsync(ct);
        if (claim is null)
            return false;

        if (claim.ReconcileOnly)
        {
            var receipt = await erp.FindReceiptAsync(claim.AssemblyId, claim.Request, ct);
            await RecordReceiptCheckAsync(claim, receipt, ct);
        }
        else
        {
            var result = await erp.PublishAsync(claim.AssemblyId, claim.Request, clock.GetUtcNow(), ct);
            await RecordDeliveryAsync(claim, result, ct);
        }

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
               OR ("State" = 'NeedsReconciliation' AND "NextAttemptAt" <= {now}
                   AND ("LeaseUntil" IS NULL OR "LeaseUntil" <= {now}))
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

            job.HasUnconfirmedDelivery = true;
            if (job.AttemptCount >= MaxAttempts)
                AwaitReceipt(job, now, "The final delivery lease expired.");
        }

        var release = await db.Releases.SingleAsync(x => x.Id == job.ReleaseId, ct);
        var plan = ReleaseService.ReadPlan(release);
        var token = Guid.NewGuid();
        job.LeaseToken = token;
        job.LeaseUntil = now + LeaseDuration;
        var reconcileOnly = job.State == PublishState.NeedsReconciliation;
        if (!reconcileOnly)
        {
            job.State = PublishState.Publishing;
            job.AttemptCount++;
            db.PublishAttempts.Add(new PublishAttempt { ReleaseId = release.Id, Number = job.AttemptCount, StartedAt = now });
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new Claim(release.AssemblyId, token, job.AttemptCount, reconcileOnly,
            new ErpPublishRequest(release.Id, release.Revision, plan.ExpectedVersion, plan.Lines));
    }

    private async Task RecordDeliveryAsync(Claim claim, ErpPublishResult result, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var id = claim.Request.ReleaseId;
        await using var db = await database.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var job = await LockJobAsync(db, id, ct);
        if (job.LeaseToken != claim.Token)
            return;

        var attempt = (await db.PublishAttempts.FindAsync([id, claim.Number], ct))!;
        ClearLease(job);
        job.Error = result.Error;
        job.HasUnconfirmedDelivery |= result.OutcomeUncertain;
        attempt.Detail = result.Error;
        attempt.FinishedAt = now;

        if (result.Receipt is not null)
        {
            MarkPublished(job, result.Receipt);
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
        else if (job.HasUnconfirmedDelivery)
        {
            AwaitReceipt(job, now, result.Error);
            attempt.Outcome = "Outcome unconfirmed";
        }
        else
        {
            job.State = PublishState.Failed;
            attempt.Outcome = "Failed";
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private async Task RecordReceiptCheckAsync(Claim claim, ErpReceipt? receipt, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await using var db = await database.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var job = await LockJobAsync(db, claim.Request.ReleaseId, ct);
        if (job.LeaseToken != claim.Token)
            return;

        ClearLease(job);
        if (receipt is not null)
        {
            MarkPublished(job, receipt);
            job.ReconciledAt = now;
        }
        else
        {
            // A missing receipt can precede an in-flight ERP commit.
            job.NextAttemptAt = now + ReceiptCheckInterval;
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private static async Task<PublishJob> LockJobAsync(ReleaseDb db, Guid id, CancellationToken ct)
    {
        var matching = await db.PublishJobs.FromSql($"""
            SELECT * FROM publish_jobs WHERE "ReleaseId" = {id} FOR UPDATE
            """).ToListAsync(ct);
        return matching.Single();
    }

    private static void AwaitReceipt(PublishJob job, DateTimeOffset now, string? deliveryError)
    {
        job.State = PublishState.NeedsReconciliation;
        job.NextAttemptAt = now;
        job.Error = $"The ERP may have published this revision. Checking for its receipt. {deliveryError}".TrimEnd();
    }

    private static void MarkPublished(PublishJob job, ErpReceipt receipt)
    {
        job.State = PublishState.Published;
        job.ErpVersion = receipt.Version;
        job.HasUnconfirmedDelivery = false;
        job.Error = null;
    }

    private static void ClearLease(PublishJob job)
    {
        job.LeaseToken = null;
        job.LeaseUntil = null;
    }

    private sealed record Claim(string AssemblyId, Guid Token, int Number, bool ReconcileOnly, ErpPublishRequest Request);
}
