namespace ReleaseHub;

public sealed record AuditEntry(string Action, DateTimeOffset OccurredAt, string Actor, string? Detail);

public sealed class ReleaseEvent
{
    public long Id { get; init; }
    public Guid ReleaseId { get; init; }
    public DateTimeOffset OccurredAt { get; init; }
    public required string Action { get; init; }
    public required string ActorSubject { get; init; }
    public required string ActorName { get; init; }
    public string? Detail { get; init; }

    internal static ReleaseEvent Record(Guid id, DateTimeOffset at, ReleaseActor actor, string action, string? detail = null) =>
        new()
        {
            ReleaseId = id,
            OccurredAt = at,
            ActorSubject = actor.Subject,
            ActorName = actor.DisplayName,
            Action = action,
            Detail = detail
        };

    internal AuditEntry ToEntry() => new(Action, OccurredAt, ActorName, Detail);
}
