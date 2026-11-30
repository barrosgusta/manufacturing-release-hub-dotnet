using System.Text.Json;

namespace ReleaseHub;

public sealed record BomImport(string AssemblyId, string Revision, IReadOnlyList<BomLine> Lines);

public sealed record BomLine(string Id, string PartNumber, decimal Quantity, string? ParentId = null);

public sealed record ErpLine(string Id, string PartNumber, decimal Quantity, string? ParentId, bool ManagedByImport);

public sealed record ErpAssembly(string AssemblyId, int Version, IReadOnlyList<ErpLine> Lines);

public sealed record ErpPublishRequest(Guid ReleaseId, string Revision, int ExpectedVersion, IReadOnlyList<ErpLine> Lines);

public sealed record ErpReceipt(Guid ReleaseId, string Revision, int Version);

public sealed record BomChange(string Kind, ErpLine? Before, ErpLine? After);

public sealed record PublishPlan(int ExpectedVersion, IReadOnlyList<ErpLine> Lines, IReadOnlyList<BomChange> Changes);

public sealed class ReleaseRuleException(string message) : Exception(message);

public static class BomPlanner
{
    private static readonly JsonSerializerOptions JsonOptions = JsonSerializerOptions.Web;

    public static BomImport Read(string json)
    {
        return JsonSerializer.Deserialize<BomImport>(json, JsonOptions)
            ?? throw new ReleaseRuleException("Provide a BOM document.");
    }

    public static void Validate(BomImport import)
    {
        if (!IsIdentifier(import.AssemblyId) || !IsIdentifier(import.Revision))
            throw new ReleaseRuleException("Use 1–50 letters, digits, hyphens, or underscores for the assembly ID and revision.");
        if (import.Lines is null || import.Lines.Count is < 1 or > 250)
            throw new ReleaseRuleException("Provide between 1 and 250 BOM lines.");
        if (import.Lines.Any(line => line is null))
            throw new ReleaseRuleException("Every BOM line must be an object.");

        ValidateHierarchy(import.Lines.Select(line =>
            new ErpLine(line.Id, line.PartNumber, line.Quantity, line.ParentId, true)));
    }

    public static PublishPlan Plan(BomImport import, ErpAssembly current)
    {
        var before = current.Lines.ToDictionary(line => line.Id, StringComparer.Ordinal);
        var desired = current.Lines.Where(line => !line.ManagedByImport).ToDictionary(line => line.Id, StringComparer.Ordinal);

        foreach (var line in import.Lines)
        {
            if (!desired.TryAdd(line.Id, new ErpLine(line.Id, line.PartNumber, line.Quantity, line.ParentId, true)))
                throw new ReleaseRuleException($"Line {line.Id} is maintained in the ERP. Choose a different line ID.");
        }

        ValidateHierarchy(desired.Values);
        List<BomChange> changes = [];
        foreach (var id in before.Keys.Union(desired.Keys).Order(StringComparer.Ordinal))
        {
            before.TryGetValue(id, out var previous);
            desired.TryGetValue(id, out var next);
            if (previous == next)
            {
                if (previous is { ManagedByImport: false })
                    changes.Add(new BomChange("Preserve", previous, next));
            }
            else
            {
                var kind = previous is null ? "Add" : next is null ? "Remove" : "Update";
                changes.Add(new BomChange(kind, previous, next));
            }
        }

        if (changes.All(change => change.Kind == "Preserve"))
            throw new ReleaseRuleException("The imported BOM matches the ERP. There are no changes to publish.");

        return new PublishPlan(current.Version, desired.Values.OrderBy(line => line.Id, StringComparer.Ordinal).ToArray(), changes);
    }

    private static void ValidateHierarchy(IEnumerable<ErpLine> lines)
    {
        var byId = new Dictionary<string, ErpLine>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            if (!IsIdentifier(line.Id) || !IsIdentifier(line.PartNumber) ||
                line.Quantity is <= 0 or > 1_000_000)
                throw new ReleaseRuleException("Each line needs a valid ID, part number and quantity greater than zero.");
            if (!byId.TryAdd(line.Id, line))
                throw new ReleaseRuleException($"Line {line.Id} appears more than once.");
        }

        foreach (var line in byId.Values)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal) { line.Id };
            var parent = line.ParentId;
            while (parent is not null)
            {
                if (!visited.Add(parent))
                    throw new ReleaseRuleException($"Line {line.Id} belongs to a circular assembly.");
                if (!byId.TryGetValue(parent, out var parentLine))
                    throw new ReleaseRuleException($"Line {line.Id} references missing parent {parent}.");
                parent = parentLine.ParentId;
            }
        }
    }

    private static bool IsIdentifier(string? value) =>
        value is { Length: > 0 and <= 50 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
