using Microsoft.EntityFrameworkCore;
using ReleaseHub;
using ReleaseHub.Web.Components;

var builder = WebApplication.CreateBuilder(args);
builder.AddReleaseHubDefaults<ReleaseDb>(ReleaseTelemetry.Name);
builder.Services.AddDbContextFactory<ReleaseDb>((services, options) =>
{
    var connection = services.GetRequiredService<IConfiguration>().GetConnectionString("hubdb")
        ?? throw new InvalidOperationException("Set ConnectionStrings__hubdb to the release database.");
    options.UseNpgsql(connection, npgsql => npgsql.MigrationsAssembly(typeof(WebEntryPoint).Assembly.FullName));
});
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHttpClient<ErpClient>((services, client) =>
{
    var erpUrl = services.GetRequiredService<IConfiguration>()["Erp:Url"]
        ?? throw new InvalidOperationException("Set Erp__Url to the demo ERP base URL.");
    client.BaseAddress = new Uri(erpUrl);
    client.Timeout = TimeSpan.FromSeconds(8);
});
builder.Services.AddScoped<ReleaseService>();
builder.Services.AddRazorComponents().AddInteractiveServerComponents();

var app = builder.Build();
if (!app.Environment.IsDevelopment())
    throw new InvalidOperationException("The local demo uses a fixture reviewer. Start it in Development on loopback.");

await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ReleaseDb>();
    await db.Database.MigrateAsync();
}

app.UseStaticFiles();
app.UseAntiforgery();

app.MapReleaseHubHealth();
app.MapGet("/api/demo/bom", () => Results.Text(DemoData.ImportJson, "application/json"));
app.MapPost("/api/releases", async (BomImport input, ReleaseService releases, CancellationToken ct) =>
{
    try
    {
        var release = await releases.ImportAsync(input, ct);
        return Results.Created($"/api/releases/{release.Id}", release);
    }
    catch (ReleaseRuleException error)
    {
        return Results.BadRequest(new { error = error.Message });
    }
    catch (HttpRequestException)
    {
        return Results.Problem("The demo ERP is unavailable. Retry the import momentarily.", statusCode: 503);
    }
    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
    {
        return Results.Problem("The demo ERP timed out. Retry the import momentarily.", statusCode: 503);
    }
});
app.MapGet("/api/releases/{id:guid}", async (Guid id, ReleaseService releases, CancellationToken ct) =>
{
    var release = await releases.GetAsync(id, ct);
    return release is null ? Results.NotFound() : Results.Ok(release);
});
app.MapPost("/api/releases/{id:guid}/approval", async (Guid id, ReleaseService releases, CancellationToken ct) =>
{
    var release = await releases.ApproveAsync(id, DemoData.Reviewer, ct);
    return release is null ? Results.NotFound() : Results.Accepted($"/api/releases/{id}", release);
});

app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
await app.RunAsync();

public sealed class WebEntryPoint;
