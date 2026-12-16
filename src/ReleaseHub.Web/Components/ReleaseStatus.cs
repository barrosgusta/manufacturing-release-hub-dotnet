namespace ReleaseHub.Web.Components;

internal static class ReleaseStatus
{
    public static string Text(string status) => status switch
    {
        "Pending" => "Queued for publish",
        "NeedsReconciliation" => "Needs reconciliation",
        _ => status
    };

    public static string Css(string status) =>
        status == "NeedsReconciliation" ? "needs-reconciliation" : status.Replace(" ", "-").ToLowerInvariant();
}
