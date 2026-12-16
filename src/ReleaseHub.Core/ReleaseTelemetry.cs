using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace ReleaseHub;

public static class ReleaseTelemetry
{
    public const string Name = "ReleaseHub";
    public static readonly ActivitySource Activities = new(Name);
    private static readonly Meter Meter = new(Name);

    // IDs belong on traces and logs. Keep metric dimensions bounded.
    internal static readonly Counter<long> Imports = Meter.CreateCounter<long>("releasehub.imports",
        description: "New release previews saved for review.");
    internal static readonly Counter<long> Approvals = Meter.CreateCounter<long>("releasehub.approvals",
        description: "First approvals that queued a publish job.");
    internal static readonly Counter<long> Attempts = Meter.CreateCounter<long>("releasehub.publish.attempts",
        description: "Delivery results recorded by the worker, grouped by outcome.");
    internal static readonly Counter<long> ReceiptChecks = Meter.CreateCounter<long>("releasehub.publish.receipt_checks",
        description: "Read-only reconciliation checks, grouped by outcome.");
    internal static readonly Counter<long> Recoveries = Meter.CreateCounter<long>("releasehub.publish.recoveries",
        description: "Operator requests accepted by the publishing queue, grouped by action.");
    public static readonly Counter<long> ErpCommits = Meter.CreateCounter<long>("releasehub.erp.commits",
        description: "New assembly versions committed with a receipt.");
    public static readonly Counter<long> ErpReplays = Meter.CreateCounter<long>("releasehub.erp.replays",
        description: "Repeated requests that returned a saved receipt without changing the assembly.");
}
