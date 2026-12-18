using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using ReleaseHub;

// Aspire and Compose probe loopback. A platform health probe reaches the
// container IP directly, with no application ingress on the worker.
if (int.TryParse(Environment.GetEnvironmentVariable("RELEASE_HUB_HEALTH_PORT"), out var port))
{
    var builder = WebApplication.CreateBuilder(args);
    var host = builder.Configuration.GetValue<bool>("RELEASE_HUB_HEALTH_BIND_ALL") ? "0.0.0.0" : "localhost";
    builder.WebHost.UseUrls($"http://{host}:{port}");
    ConfigureWorker(builder);
    builder.Services.AddHealthChecks().AddCheck<DispatchHealth>("dispatch-loop");
    var app = builder.Build();
    app.MapReleaseHubHealth();
    await app.RunAsync();
}
else
{
    var builder = Host.CreateApplicationBuilder(args);
    ConfigureWorker(builder);
    await builder.Build().RunAsync();
}

static void ConfigureWorker(IHostApplicationBuilder builder)
{
    builder.AddReleaseHubDefaults<ReleaseDb>(ReleaseTelemetry.Name);
    var connection = builder.Configuration.GetConnectionString("hubdb")
        ?? throw new InvalidOperationException("Set ConnectionStrings__hubdb to the release database.");
    var erpUrl = builder.Configuration["Erp:Url"]
        ?? throw new InvalidOperationException("Set Erp__Url to the demo ERP base URL.");
    builder.Services.AddDbContextFactory<ReleaseDb>(options => options.UseNpgsql(connection));
    builder.Services.AddSingleton(TimeProvider.System);
    builder.Services.AddHttpClient<ErpClient>(client =>
    {
        client.BaseAddress = new Uri(erpUrl);
        client.Timeout = TimeSpan.FromSeconds(8);
    });
    builder.Services.AddTransient<PublishDispatcher>();
    builder.Services.AddSingleton<DispatchHealth>();
    builder.Services.AddHostedService<PublishingWorker>();
}

internal sealed class DispatchHealth : IHealthCheck
{
    // Allow the dispatch loop one lease period to complete its first poll.
    private long lastPoll = Stopwatch.GetTimestamp();

    public void MarkPolled() => Volatile.Write(ref lastPoll, Stopwatch.GetTimestamp());

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        var poll = Volatile.Read(ref lastPoll);
        return Task.FromResult(Stopwatch.GetElapsedTime(poll) < TimeSpan.FromSeconds(30)
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Unhealthy("No successful queue poll in the last 30 seconds."));
    }
}

internal sealed class PublishingWorker(IServiceScopeFactory services, DispatchHealth health,
    ILogger<PublishingWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = services.CreateAsyncScope();
                var jobs = scope.ServiceProvider.GetRequiredService<PublishDispatcher>();
                var dispatched = await jobs.DispatchNextAsync(stoppingToken);
                health.MarkPolled();
                if (dispatched)
                    continue;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error)
            {
                logger.LogError(error, "Publish dispatcher failed. Unfinished work can be reclaimed when its lease expires.");
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                continue;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), stoppingToken);
        }
    }
}
