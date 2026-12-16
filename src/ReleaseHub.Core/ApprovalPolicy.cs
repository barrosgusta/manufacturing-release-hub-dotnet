namespace ReleaseHub;

public sealed class ApprovalDeniedException(string reason) : Exception(reason);

internal static class ApprovalPolicy
{
    public static string? Restriction(string? importer, ReleaseActor reviewer)
    {
        if (string.IsNullOrWhiteSpace(importer))
            return "The original importer is unknown. Import the BOM again before approval.";
        if (importer == reviewer.Subject)
            return "You imported this revision. Another approver must review it.";
        return null;
    }
}
