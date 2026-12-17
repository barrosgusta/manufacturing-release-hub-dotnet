using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using ReleaseHub;
using ReleaseHub.Web.Components;
using ReleaseHub.Web.Security;

// The one-shot migration container needs only the schema owner's connection.
// Never start HTTP listeners or initialize authentication with those credentials.
if (args is ["--migrate"])
{
    await ReleaseDatabase.MigrateAsync(new ConfigurationBuilder().AddEnvironmentVariables().Build());
    return;
}

var builder = WebApplication.CreateBuilder(args);
var authentication = ReleaseAuthentication.Configure(builder);
builder.AddReleaseHubDefaults<ReleaseDb>(ReleaseTelemetry.Name);
builder.Services.AddDbContextFactory<ReleaseDb>((services, options) =>
    ReleaseDatabase.Configure(options, services.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHttpClient<ErpClient>((services, client) =>
{
    var erpUrl = services.GetRequiredService<IConfiguration>()["Erp:Url"]
        ?? throw new InvalidOperationException("Set Erp__Url to the demo ERP base URL.");
    client.BaseAddress = new Uri(erpUrl);
    client.Timeout = TimeSpan.FromSeconds(8);
});
builder.Services.AddScoped<ReleaseService>();
builder.Services.AddScoped<ReleaseDirectory>();
builder.Services.AddScoped<PublishOperations>();
builder.Services.AddRazorComponents().AddInteractiveServerComponents();

var app = builder.Build();

await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ReleaseDb>();
    if (app.Configuration.GetValue("Database:ApplyMigrations", true))
        await db.Database.MigrateAsync();
    else if ((await db.Database.GetPendingMigrationsAsync()).Any())
        throw new InvalidOperationException("The release database needs migrations. Run the migration job first.");
}

authentication.Use(app);
app.UseStaticFiles();
app.UseAntiforgery();

app.MapReleaseHubHealth();
var api = app.MapGroup("/api").RequireAuthorization(ReleaseAccess.Api, ReleaseAccess.Read);
api.MapGet("/operations", async (PublishOperations operations, CancellationToken ct, string? filter = null, int page = 1) =>
{
    try
    {
        return Results.Ok(await operations.ReadAsync(filter, page, ct));
    }
    catch (ReleaseRuleException error)
    {
        return Results.BadRequest(new { error = error.Message });
    }
});
api.MapPost("/operations/{id:guid}/recovery", async (Guid id, RecoveryRequest request, ClaimsPrincipal user,
    PublishOperations operations, CancellationToken ct) =>
{
    try
    {
        var result = await operations.RequestAsync(id, request, ReleaseAccess.Actor(user, ReleaseAccess.Recover), ct);
        return result switch
        {
            RecoveryResult.Queued => Results.Accepted($"/api/releases/{id}"),
            RecoveryResult.Missing => Results.NotFound(),
            _ => Results.Conflict(new { error = "This action is no longer available. Refresh Operations." })
        };
    }
    catch (ReleaseRuleException error)
    {
        return Results.BadRequest(new { error = error.Message });
    }
}).RequireAuthorization(ReleaseAccess.Recover);
api.MapGet("/demo/bom", () => Results.Text(DemoData.ImportJson, "application/json"))
    .RequireAuthorization(ReleaseAccess.Import);
api.MapPost("/releases", async (BomImport input, ClaimsPrincipal user, ReleaseService releases, CancellationToken ct) =>
{
    try
    {
        var release = await releases.ImportAsync(input, ReleaseAccess.Actor(user, ReleaseAccess.Import), ct);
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
api.MapGet("/releases", async (ClaimsPrincipal user, IAuthorizationService authorization, ReleaseDirectory directory,
    CancellationToken ct, string? q = null, string? status = null, int page = 1) =>
{
    var reviewer = (await authorization.AuthorizeAsync(user, ReleaseAccess.Approve)).Succeeded
        ? ReleaseAccess.Actor(user, ReleaseAccess.Approve) : null;
    if (status == ReleaseDirectory.Ready && reviewer is null)
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    try
    {
        return Results.Ok(await directory.SearchAsync(q, status, page, reviewer, ct));
    }
    catch (ReleaseRuleException error)
    {
        return Results.BadRequest(new { error = error.Message });
    }
});
api.MapGet("/releases/{id:guid}", async (Guid id, ReleaseService releases, CancellationToken ct) =>
{
    var release = await releases.GetAsync(id, ct);
    return release is null ? Results.NotFound() : Results.Ok(release);
});
api.MapPost("/releases/{id:guid}/approval", async (Guid id, ClaimsPrincipal user, ReleaseService releases, CancellationToken ct) =>
{
    try
    {
        var release = await releases.ApproveAsync(id, ReleaseAccess.Actor(user, ReleaseAccess.Approve), ct);
        return release is null ? Results.NotFound() : Results.Accepted($"/api/releases/{id}", release);
    }
    catch (ApprovalDeniedException error)
    {
        return Results.Problem(error.Message, statusCode: StatusCodes.Status403Forbidden);
    }
}).RequireAuthorization(ReleaseAccess.Approve);

app.MapRazorComponents<App>().AddInteractiveServerRenderMode(options =>
    options.ConfigureConnection = connection => connection.CloseOnAuthenticationExpiration = true)
    .RequireAuthorization(ReleaseAccess.Read);
await app.RunAsync();

public sealed class WebEntryPoint;
