using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ReleaseHub;

public sealed class PublishDispatcher(IDbContextFactory<ReleaseDb> database, ErpClient erp, TimeProvider clock,
    ILogger<PublishDispatcher> logger)
{
    private const int MaxAttempts = 5;
    private static readonly ReleaseActor Worker = new("system:publisher", "Publishing worker");
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ReceiptCheckInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ManualRetryDelay = TimeSpan.FromSeconds(30);

    public async Task<bool> DispatchNextAsync(CancellationToken ct = default)
    {
        var claim = await ClaimAsync(ct);
        if (claim is null)
            return false;

        // The producer may have exited. Missing context on older jobs starts a fresh trace.
        ActivityContext.TryParse(claim.TraceParent, null, isRemote: true, out var parent);
        using var activity = ReleaseTelemetry.Activities.StartActivity(
            claim.ReconcileOnly ? "publish.reconcile" : "publish.attempt", ActivityKind.Consumer, parent);
        activity?.SetTag("release.id", claim.Request.ReleaseId.ToString());
        activity?.SetTag("publish.attempt", claim.Number);
        if (claim.ReconcileOnly)
        {
            var receipt = await erp.FindReceiptAsync(claim.AssemblyId, claim.Request, ct);
            await RecordReceiptCheckAsync(claim, receipt, activity, ct);
        }
        else
        {
            var result = await erp.PublishAsync(claim.AssemblyId, claim.Request, clock.GetUtcNow(), ct);
            await RecordDeliveryAsync(claim, result, activity, ct);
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
                db.ReleaseEvents.Add(ReleaseEvent.Record(job.ReleaseId, now, Worker, expired.Outcome, expired.Detail));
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
        return new Claim(release.AssemblyId, token, job.AttemptCount, reconcileOnly, job.TraceParent,
            new ErpPublishRequest(release.Id, release.Revision, plan.ExpectedVersion, plan.Lines));
    }

    private async Task RecordDeliveryAsync(Claim claim, ErpPublishResult result, Activity? activity, CancellationToken ct)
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
            // Only a known, retryable rejection can be handed back to an operator.
            // A lost acknowledgement always goes through receipt reconciliation above.
            job.RetryAvailableAt = result.CanRetry ? now + (result.RetryAfter ?? ManualRetryDelay) : null;
            attempt.Outcome = "Failed";
        }

        db.ReleaseEvents.Add(ReleaseEvent.Record(id, now, Worker, attempt.Outcome,
            result.Receipt is { } receipt ? $"ERP version {receipt.Version}." : attempt.Detail));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        activity?.SetTag("publish.outcome", attempt.Outcome);
        if (result.Receipt is null)
            activity?.SetStatus(ActivityStatusCode.Error, result.Error);
        ReleaseTelemetry.Attempts.Add(1, new KeyValuePair<string, object?>("outcome", attempt.Outcome));
        logger.LogInformation("Release {ReleaseId} attempt {Attempt} finished with {Outcome}. ERP version {ErpVersion}",
            id, claim.Number, attempt.Outcome, job.ErpVersion);
    }

    private async Task RecordReceiptCheckAsync(Claim claim, ErpReceipt? receipt, Activity? activity, CancellationToken ct)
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
            db.ReleaseEvents.Add(ReleaseEvent.Record(job.ReleaseId, now, Worker, "Receipt recovered",
                $"Confirmed ERP version {receipt.Version} without resubmitting."));
        }
        else
        {
            // A missing receipt can precede an in-flight ERP commit.
            job.NextAttemptAt = now + ReceiptCheckInterval;
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        var outcome = receipt is null ? "Waiting" : "Reconciled";
        activity?.SetTag("publish.outcome", outcome);
        ReleaseTelemetry.ReceiptChecks.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
        logger.LogInformation("Receipt check for {ReleaseId} finished with {Outcome}", claim.Request.ReleaseId, outcome);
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

    private sealed record Claim(string AssemblyId, Guid Token, int Number, bool ReconcileOnly, string? TraceParent,
        ErpPublishRequest Request);
}
