using Microsoft.EntityFrameworkCore;
using ReleaseHub;

var builder = Host.CreateApplicationBuilder(args);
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
builder.Services.AddHostedService<PublishingWorker>();
await builder.Build().RunAsync();

internal sealed class PublishingWorker(IServiceScopeFactory services, ILogger<PublishingWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = services.CreateAsyncScope();
                var jobs = scope.ServiceProvider.GetRequiredService<PublishDispatcher>();
                if (await jobs.DispatchNextAsync(stoppingToken))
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
