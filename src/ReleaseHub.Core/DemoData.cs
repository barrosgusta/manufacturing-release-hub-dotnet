namespace ReleaseHub;

public static class DemoData
{
    public const string AssemblyId = "FRAME-01";
    public const string Importer = "Alex Demo";
    public const string Reviewer = "Morgan Demo";
    public const string Operator = "Riley Demo";
    public const string ImportJson = """
        {
          "assemblyId": "FRAME-01",
          "revision": "R2",
          "lines": [
            { "id": "L-01", "partNumber": "UPRIGHT", "quantity": 4 },
            { "id": "L-03", "partNumber": "CROSSBAR-KIT", "quantity": 1 },
            { "id": "L-04", "partNumber": "FASTENER", "quantity": 8, "parentId": "L-03" }
          ]
        }
        """;

    public static ErpAssembly InitialAssembly { get; } = new(AssemblyId, 1,
        [
            new("L-01", "UPRIGHT", 2, null, true),
            new("L-02", "BRACE", 1, null, true),
            new("M-01", "SAFETY-TAG", 1, null, false)
        ]);
}
