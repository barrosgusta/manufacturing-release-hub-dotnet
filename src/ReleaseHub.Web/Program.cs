using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using ReleaseHub;
using ReleaseHub.Web.Components;
using ReleaseHub.Web.Security;

var builder = WebApplication.CreateBuilder(args);
var authentication = ReleaseAuthentication.Configure(builder);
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

await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ReleaseDb>();
    await db.Database.MigrateAsync();
}

authentication.Use(app);
app.UseStaticFiles();
app.UseAntiforgery();

app.MapReleaseHubHealth();
var api = app.MapGroup("/api").RequireAuthorization(ReleaseAccess.Api, ReleaseAccess.Read);
api.MapGet("/demo/bom", () => Results.Text(DemoData.ImportJson, "application/json"))
    .RequireAuthorization(ReleaseAccess.Import);
api.MapPost("/releases", async (BomImport input, ClaimsPrincipal user, ReleaseService releases, CancellationToken ct) =>
{
    try
    {
        var release = await releases.ImportAsync(input, ReleaseAccess.Actor(user), ct);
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
}).RequireAuthorization(ReleaseAccess.Import);
api.MapGet("/releases/{id:guid}", async (Guid id, ReleaseService releases, CancellationToken ct) =>
{
    var release = await releases.GetAsync(id, ct);
    return release is null ? Results.NotFound() : Results.Ok(release);
});
api.MapPost("/releases/{id:guid}/approval", async (Guid id, ClaimsPrincipal user, ReleaseService releases, CancellationToken ct) =>
{
    var release = await releases.ApproveAsync(id, ReleaseAccess.Actor(user), ct);
    return release is null ? Results.NotFound() : Results.Accepted($"/api/releases/{id}", release);
}).RequireAuthorization(ReleaseAccess.Approve);

app.MapRazorComponents<App>().AddInteractiveServerRenderMode(options =>
    options.ConfigureConnection = connection => connection.CloseOnAuthenticationExpiration = true)
    .RequireAuthorization(ReleaseAccess.Read);
await app.RunAsync();

public sealed class WebEntryPoint;
