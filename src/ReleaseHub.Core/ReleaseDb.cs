using Microsoft.EntityFrameworkCore;

namespace ReleaseHub;

public sealed class ReleaseDb(DbContextOptions<ReleaseDb> options) : DbContext(options)
{
    public DbSet<Release> Releases => Set<Release>();
    public DbSet<PublishJob> PublishJobs => Set<PublishJob>();
    public DbSet<PublishAttempt> PublishAttempts => Set<PublishAttempt>();
    public DbSet<ReleaseEvent> ReleaseEvents => Set<ReleaseEvent>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<Release>(entity =>
        {
            entity.ToTable("releases", table => table.HasCheckConstraint("ck_separate_reviewer",
                """
                "ApprovedAt" IS NULL OR ("ImportedBySubject" IS NOT NULL AND "ApprovedBySubject" IS NOT NULL
                    AND "ImportedBySubject" <> "ApprovedBySubject")
                """));
            entity.HasIndex(x => new { x.CreatedAt, x.Id });
            entity.Property(x => x.PlanJson).HasColumnType("jsonb");
            entity.Property(x => x.AssemblyId).HasMaxLength(50);
            entity.Property(x => x.Revision).HasMaxLength(50);
        });
        model.Entity<ReleaseEvent>(entity =>
        {
            entity.ToTable("release_events");
            entity.HasOne<Release>().WithMany().HasForeignKey(x => x.ReleaseId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(x => new { x.ReleaseId, x.Id });
        });
        model.Entity<PublishJob>(entity =>
        {
            entity.ToTable("publish_jobs");
            entity.HasKey(x => x.ReleaseId);
            entity.HasOne<Release>().WithOne().HasForeignKey<PublishJob>(x => x.ReleaseId);
            entity.Property(x => x.State).HasConversion<string>().HasMaxLength(24);
            entity.Property(x => x.TraceParent).HasMaxLength(55);
            entity.HasIndex(x => new { x.State, x.NextAttemptAt });
        });
        model.Entity<PublishAttempt>(entity =>
        {
            entity.ToTable("publish_attempts");
            entity.HasKey(x => new { x.ReleaseId, x.Number });
            entity.HasOne<PublishJob>().WithMany().HasForeignKey(x => x.ReleaseId);
        });
    }
}

public sealed class Release
{
    public Guid Id { get; init; }
    public required string AssemblyId { get; init; }
    public required string Revision { get; init; }
    public required string PlanJson { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public string? ImportedBy { get; init; }
    public string? ImportedBySubject { get; init; }
    public string? ApprovedBySubject { get; set; }
    public string? ApprovedBy { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }
}

public enum PublishState { Pending, Publishing, Published, Failed, NeedsReconciliation }

public sealed class PublishJob
{
    public Guid ReleaseId { get; init; }
    public string? TraceParent { get; init; }
    public PublishState State { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public Guid? LeaseToken { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public int AttemptCount { get; set; }
    public DateTimeOffset? RetryAvailableAt { get; set; }
    public int RecoveryVersion { get; set; }
    public bool HasUnconfirmedDelivery { get; set; }
    public int? ErpVersion { get; set; }
    public DateTimeOffset? ReconciledAt { get; set; }
    public string? Error { get; set; }
}

public sealed class PublishAttempt
{
    public Guid ReleaseId { get; init; }
    public int Number { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; set; }
    public string Outcome { get; set; } = "Started";
    public string? Detail { get; set; }
}

public sealed record ReleaseDetails(Guid Id, string AssemblyId, string Revision, PublishPlan Plan,
    DateTimeOffset CreatedAt, string? ApprovedBy, DateTimeOffset? ApprovedAt, string Status,
    int? ErpVersion, string? Error, IReadOnlyList<PublishAttempt> Attempts, DateTimeOffset? ReconciledAt,
    string? ImportedBy, IReadOnlyList<AuditEntry> Audit)
{
    internal string? ImportedBySubject { get; init; }

    public string? ApprovalRestriction(ReleaseActor reviewer) =>
        ApprovalPolicy.Restriction(ImportedBySubject, reviewer);
}
