using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ReleaseHub;

var builder = WebApplication.CreateBuilder(args);
builder.AddReleaseHubDefaults<ErpDb>(ReleaseTelemetry.Name);
builder.Services.AddDbContext<ErpDb>((services, options) =>
{
    var connection = services.GetRequiredService<IConfiguration>().GetConnectionString("erpdb")
        ?? throw new InvalidOperationException("Set ConnectionStrings__erpdb to the dedicated demo ERP database.");
    options.UseNpgsql(connection);
});
var app = builder.Build();

// Opt-in local rehearsal. The first five writes are refused before the transaction.
// The existing post-commit 503 then exercises the worker's receipt-only path.
var recoveryDemo = app.Environment.IsDevelopment() && app.Configuration.GetValue<bool>("Erp:RecoveryDemo");
var holdAck = app.Environment.IsDevelopment() && app.Configuration.GetValue<bool>("Erp:HoldFirstAck");
var refusalsLeft = 5;
var receiptDelay = 1;

await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ErpDb>();
    await db.Database.EnsureCreatedAsync();
}

app.MapReleaseHubHealth();
app.MapGet("/api/assemblies/{id}", async (string id, ErpDb db, CancellationToken ct) =>
{
    var record = await db.Assemblies.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
    return record is null
        ? Results.NotFound()
        : Results.Ok(new ErpAssembly(record.Id, record.Version, ErpDb.ReadLines(record)));
});
app.MapGet("/api/assemblies/{id}/receipts", async (string id, ErpDb db, CancellationToken ct) =>
    await db.Receipts.AsNoTracking().Where(x => x.AssemblyId == id).OrderBy(x => x.Version)
        .Select(x => new ErpReceipt(x.ReleaseId, x.Revision, x.Version)).ToListAsync(ct));

app.MapGet("/api/assemblies/{id}/receipts/{releaseId:guid}", async (
    string id, Guid releaseId, ErpDb db, CancellationToken ct) =>
{
    var receipt = await db.Receipts.AsNoTracking().Where(x => x.AssemblyId == id && x.ReleaseId == releaseId)
        .Select(x => new ErpReceipt(x.ReleaseId, x.Revision, x.Version)).SingleOrDefaultAsync(ct);
    if (recoveryDemo && receipt is not null && Interlocked.Exchange(ref receiptDelay, 0) == 1)
        return Results.NotFound();
    return receipt is null ? Results.NotFound() : Results.Ok(receipt);
});

app.MapPost("/api/assemblies/{id}/publishes", async (
    string id, ErpPublishRequest request, ErpDb db, IConfiguration configuration, HttpResponse response, CancellationToken ct) =>
{
    if (recoveryDemo && Interlocked.Decrement(ref refusalsLeft) >= 0)
    {
        response.Headers.RetryAfter = "2";
        return Results.StatusCode(StatusCodes.Status429TooManyRequests);
    }
    using var activity = ReleaseTelemetry.Activities.StartActivity("erp.publish");
    activity?.SetTag("release.id", request.ReleaseId.ToString());

    void RecordReceipt(string outcome, int version)
    {
        activity?.SetTag("erp.receipt", outcome);
        activity?.SetTag("erp.version", version);
        app.Logger.LogInformation("ERP receipt {Outcome} for release {ReleaseId} at version {ErpVersion}",
            outcome, request.ReleaseId, version);
    }

    // Serializing writers on the assembly row makes both the version check and
    // receipt lookup atomic with respect to another publisher.
    await using var tx = await db.Database.BeginTransactionAsync(ct);
    var records = await db.Assemblies.FromSql($"""
        SELECT * FROM erp_assemblies WHERE "Id" = {id} FOR UPDATE
        """).ToListAsync(ct);
    var assembly = records.SingleOrDefault();
    if (assembly is null)
        return Results.NotFound();

    var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request, JsonSerializerOptions.Web)));
    var existing = await db.Receipts.FindAsync([request.ReleaseId], ct);
    if (existing is not null)
    {
        if (existing.AssemblyId != id || existing.RequestHash != hash)
            return Results.Conflict();
        ReleaseTelemetry.ErpReplays.Add(1);
        RecordReceipt("replayed", existing.Version);
        return Results.Ok(new ErpReceipt(existing.ReleaseId, existing.Revision, existing.Version));
    }

    if (assembly.Version != request.ExpectedVersion || request.Lines is null)
        return Results.Conflict();

    var manualLines = ErpDb.ReadLines(assembly).Where(x => !x.ManagedByImport).OrderBy(x => x.Id, StringComparer.Ordinal);
    var proposedManualLines = request.Lines.Where(x => !x.ManagedByImport).OrderBy(x => x.Id, StringComparer.Ordinal);
    if (!manualLines.SequenceEqual(proposedManualLines) ||
        request.Lines.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() != request.Lines.Count)
        return Results.UnprocessableEntity();

    assembly.Version++;
    assembly.LinesJson = JsonSerializer.Serialize(request.Lines, JsonSerializerOptions.Web);
    db.Receipts.Add(new SavedReceipt
    {
        ReleaseId = request.ReleaseId,
        AssemblyId = id,
        RequestHash = hash,
        Revision = request.Revision,
        Version = assembly.Version
    });
    await db.SaveChangesAsync(ct);
    await tx.CommitAsync(ct);
    ReleaseTelemetry.ErpCommits.Add(1);
    RecordReceipt("committed", assembly.Version);

    // The process recovery test observes the durable receipt and kills the worker
    // while its HTTP request is still in flight. Replays return above without waiting.
    if (holdAck)
        await Task.Delay(TimeSpan.FromSeconds(15), ct);

    if (configuration.GetValue<bool>("Erp:FailFirstAck"))
        return Results.Problem("Synthetic acknowledgement failure after commit.", statusCode: 503);

    return Results.Ok(new ErpReceipt(request.ReleaseId, request.Revision, assembly.Version));
});

await app.RunAsync();

public sealed class MockErpEntryPoint;

public sealed class ErpDb(DbContextOptions<ErpDb> options) : DbContext(options)
{
    public DbSet<AssemblyRow> Assemblies => Set<AssemblyRow>();
    public DbSet<SavedReceipt> Receipts => Set<SavedReceipt>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<AssemblyRow>(entity =>
        {
            entity.ToTable("erp_assemblies");
            entity.Property(x => x.LinesJson).HasColumnType("jsonb");
            entity.HasData(new AssemblyRow
            {
                Id = DemoData.AssemblyId,
                Version = DemoData.InitialAssembly.Version,
                LinesJson = JsonSerializer.Serialize(DemoData.InitialAssembly.Lines, JsonSerializerOptions.Web)
            });
        });
        model.Entity<SavedReceipt>(entity =>
        {
            entity.ToTable("erp_receipts");
            entity.HasKey(x => x.ReleaseId);
            entity.HasIndex(x => new { x.AssemblyId, x.Version }).IsUnique();
            entity.HasOne<AssemblyRow>().WithMany().HasForeignKey(x => x.AssemblyId);
        });
    }

    public static IReadOnlyList<ErpLine> ReadLines(AssemblyRow row) =>
        JsonSerializer.Deserialize<ErpLine[]>(row.LinesJson, JsonSerializerOptions.Web)!;
}

public sealed class AssemblyRow
{
    public required string Id { get; init; }
    public int Version { get; set; }
    public required string LinesJson { get; set; }
}

public sealed class SavedReceipt
{
    public Guid ReleaseId { get; init; }
    public required string AssemblyId { get; init; }
    public required string RequestHash { get; init; }
    public required string Revision { get; init; }
    public int Version { get; init; }
}
