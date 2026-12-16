using System.Data;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ReleaseHub;

public sealed record RecoveryRequest(string? Action, int? Version, string? Reason)
{
    public const string CheckReceipt = "CheckReceipt";
    public const string RetryDelivery = "RetryDelivery";
    public const int MaxReasonLength = 240;
}

public enum RecoveryResult { Queued, Missing, Conflict }

public sealed record OperationRow(Guid ReleaseId, string AssemblyId, string Revision, DateTimeOffset ApprovedAt,
    string Status, int Attempts, string? Error, int? ErpVersion, DateTimeOffset? NextActionAt,
    string? AvailableAction, int RecoveryVersion);

public sealed record OperationsSnapshot(DateTimeOffset AsOf, int Reconciliation, int Failed, int Active,
    int Published, string Filter, int Page, int Total, IReadOnlyList<OperationRow> Items)
{
    public int PageCount => (int)Math.Ceiling(Total / (double)PublishOperations.PageSize);
}

public sealed class PublishOperations(IDbContextFactory<ReleaseDb> database, TimeProvider clock,
    ILogger<PublishOperations> logger)
{
    public const int PageSize = 10;

    public async Task<OperationsSnapshot> ReadAsync(string? filter, int page, CancellationToken ct)
    {
        if (page < 1 || page > int.MaxValue / PageSize)
            throw new ReleaseRuleException("Use a valid page number starting at 1.");

        filter ??= "attention";
        PublishState[] included = filter switch
        {
            "attention" => [PublishState.NeedsReconciliation, PublishState.Failed],
            "reconciliation" => [PublishState.NeedsReconciliation],
            "failed" => [PublishState.Failed],
            "active" => [PublishState.Pending, PublishState.Publishing],
            "published" => [PublishState.Published],
            _ => throw new ReleaseRuleException("Select a valid publishing queue.")
        };

        await using var db = await database.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var now = clock.GetUtcNow();
        var jobs = db.PublishJobs.AsNoTracking();
        var counts = await jobs.GroupBy(j => j.State).Select(g => new { State = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.State, x => x.Count, ct);
        var total = included.Sum(state => counts.GetValueOrDefault(state));
        var rows = await (from job in jobs
                          join release in db.Releases on job.ReleaseId equals release.Id
                          where included.Contains(job.State)
                          orderby release.ApprovedAt descending, release.Id descending
                          select new { Job = job, release.AssemblyId, release.Revision, release.ApprovedAt })
            .Skip((page - 1) * PageSize).Take(PageSize).ToListAsync(ct);
        await tx.CommitAsync(ct);
        var items = rows.Select(x => new OperationRow(x.Job.ReleaseId, x.AssemblyId, x.Revision,
            x.ApprovedAt!.Value, x.Job.State.ToString(), x.Job.AttemptCount, x.Job.Error, x.Job.ErpVersion,
            NextActionAt(x.Job), AvailableAction(x.Job, now), x.Job.RecoveryVersion)).ToArray();
        return new OperationsSnapshot(now, counts.GetValueOrDefault(PublishState.NeedsReconciliation),
            counts.GetValueOrDefault(PublishState.Failed),
            counts.GetValueOrDefault(PublishState.Pending) + counts.GetValueOrDefault(PublishState.Publishing),
            counts.GetValueOrDefault(PublishState.Published), filter, page, total, items);
    }

    public async Task<RecoveryResult> RequestAsync(Guid releaseId, RecoveryRequest request,
        ReleaseActor actor, CancellationToken ct)
    {
        if (request.Action is not (RecoveryRequest.CheckReceipt or RecoveryRequest.RetryDelivery) ||
            request.Version is null or < 0)
            throw new ReleaseRuleException("Provide the action and recovery version shown in Operations.");
        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > RecoveryRequest.MaxReasonLength)
            throw new ReleaseRuleException($"Give a reason of up to {RecoveryRequest.MaxReasonLength} characters.");

        using var activity = ReleaseTelemetry.Activities.StartActivity("publish.recovery.request");
        activity?.SetTag("release.id", releaseId.ToString());
        activity?.SetTag("recovery.action", request.Action);
        await using var db = await database.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var jobs = await db.PublishJobs.FromSql($"""
            SELECT * FROM publish_jobs WHERE "ReleaseId" = {releaseId} FOR UPDATE
            """).ToListAsync(ct);
        var job = jobs.SingleOrDefault();
        if (job is null)
            return RecoveryResult.Missing;
        var now = clock.GetUtcNow();
        if (job.RecoveryVersion != request.Version || AvailableAction(job, now) != request.Action)
            return RecoveryResult.Conflict;

        // The existing worker owns ERP I/O. A receipt lookup must never transition to a delivery.
        if (request.Action == RecoveryRequest.RetryDelivery)
        {
            job.State = PublishState.Pending;
            job.RetryAvailableAt = null;
        }
        job.NextAttemptAt = now;
        job.RecoveryVersion++;
        db.ReleaseEvents.Add(ReleaseEvent.Record(releaseId, now, actor,
            request.Action == RecoveryRequest.CheckReceipt ? "Receipt check requested" : "Delivery retry requested",
            request.Reason.Trim()));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        ReleaseTelemetry.Recoveries.Add(1, new KeyValuePair<string, object?>("action", request.Action));
        logger.LogInformation("Queued {RecoveryAction} for release {ReleaseId}", request.Action, releaseId);
        return RecoveryResult.Queued;
    }

    private static string? AvailableAction(PublishJob job, DateTimeOffset now)
    {
        if (job.LeaseToken is not null || job.LeaseUntil is not null || job.ErpVersion is not null)
            return null;
        return job.State switch
        {
            PublishState.NeedsReconciliation when job.NextAttemptAt > now => RecoveryRequest.CheckReceipt,
            PublishState.Failed when !job.HasUnconfirmedDelivery && job.RetryAvailableAt <= now =>
                RecoveryRequest.RetryDelivery,
            _ => null
        };
    }

    private static DateTimeOffset? NextActionAt(PublishJob job) => job.State switch
    {
        PublishState.Failed => job.RetryAvailableAt,
        PublishState.Pending => job.NextAttemptAt,
        PublishState.NeedsReconciliation when job.LeaseToken is null => job.NextAttemptAt,
        _ => null
    };
}
