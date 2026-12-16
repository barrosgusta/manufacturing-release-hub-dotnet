using Microsoft.EntityFrameworkCore;

namespace ReleaseHub;

public sealed record ReleaseSummary(Guid Id, string AssemblyId, string Revision, DateTimeOffset CreatedAt,
    string? ImportedBy, string? ApprovedBy, string Status);

public sealed record ReleasePage(int Page, int Total, IReadOnlyList<ReleaseSummary> Items)
{
    public int PageSize => ReleaseDirectory.PageSize;
    public int PageCount => (int)Math.Ceiling(Total / (double)PageSize);
}

public sealed class ReleaseDirectory(IDbContextFactory<ReleaseDb> database)
{
    public const string Ready = "Ready";
    public const string InReview = "InReview";
    public const int PageSize = 10;

    public async Task<ReleasePage> SearchAsync(string? query, string? status, int page, ReleaseActor? reviewer,
        CancellationToken ct)
    {
        if (page < 1 || page > int.MaxValue / PageSize)
            throw new ReleaseRuleException("Use a valid page number starting at 1.");
        if (query?.Length > 50)
            throw new ReleaseRuleException("Search by assembly or revision using up to 50 characters.");

        await using var db = await database.CreateDbContextAsync(ct);
        var rows = from release in db.Releases.AsNoTracking()
                   join job in db.PublishJobs on release.Id equals job.ReleaseId into jobs
                   from job in jobs.DefaultIfEmpty()
                   select new { Release = release, State = (PublishState?)job.State };

        if (!string.IsNullOrWhiteSpace(query))
        {
            var text = query.Trim().ToUpperInvariant();
            rows = rows.Where(x => x.Release.AssemblyId.ToUpper().Contains(text) ||
                                   x.Release.Revision.ToUpper().Contains(text));
        }

        if (status == Ready)
        {
            if (reviewer is null)
                throw new ReleaseRuleException("Only approvers have a personal review queue.");
            rows = rows.Where(x => x.Release.ApprovedAt == null && x.Release.ImportedBySubject != null &&
                x.Release.ImportedBySubject != reviewer.Subject);
        }
        else if (status == InReview)
            rows = rows.Where(x => x.Release.ApprovedAt == null);
        else if (!string.IsNullOrEmpty(status))
        {
            if (!Enum.TryParse<PublishState>(status, out var state) || !Enum.IsDefined(state) || status != state.ToString())
                throw new ReleaseRuleException("Select a valid release status.");
            rows = rows.Where(x => x.State == state);
        }

        // Keep the count and page consistent while a worker or reviewer changes a release.
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var total = await rows.CountAsync(ct);
        var items = await rows.OrderByDescending(x => x.Release.CreatedAt).ThenByDescending(x => x.Release.Id)
            .Skip((page - 1) * PageSize).Take(PageSize)
            .Select(x => new ReleaseSummary(x.Release.Id, x.Release.AssemblyId, x.Release.Revision,
                x.Release.CreatedAt, x.Release.ImportedBy, x.Release.ApprovedBy,
                x.State == null ? "In review" : x.State.Value.ToString()))
            .ToListAsync(ct);
        await tx.CommitAsync(ct);
        return new ReleasePage(page, total, items);
    }
}
