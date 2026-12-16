using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace ReleaseHub.IntegrationTests;

public abstract class ReleaseIntegrationTest : IAsyncLifetime
{
    private PostgreSqlContainer? container;
    protected string? adminConnection;
    private readonly string hubName = "hub_" + Guid.NewGuid().ToString("N");
    protected readonly string erpName = "erp_" + Guid.NewGuid().ToString("N");
    private string hubConnection = "";
    private string erpConnection = "";

    public async ValueTask InitializeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        adminConnection = Environment.GetEnvironmentVariable("RELEASE_HUB_TEST_POSTGRES");
        if (string.IsNullOrWhiteSpace(adminConnection))
        {
            container = new PostgreSqlBuilder("postgres:18.7-trixie").Build();
            await container.StartAsync(ct);
            adminConnection = container.GetConnectionString();
        }

        await using var postgres = new NpgsqlConnection(adminConnection);
        await postgres.OpenAsync(ct);
        await ExecuteAsync(postgres, $"CREATE DATABASE {hubName}", ct);
        await ExecuteAsync(postgres, $"CREATE DATABASE {erpName}", ct);
        hubConnection = ForDatabase(hubName);
        erpConnection = ForDatabase(erpName);
    }

    protected WebApplicationFactory<MockErpEntryPoint> CreateErpApp(bool failFirstAck, bool recoveryDemo = false) =>
        new WebApplicationFactory<MockErpEntryPoint>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ConnectionStrings:erpdb"] = erpConnection,
                    ["Erp:FailFirstAck"] = failFirstAck.ToString(),
                    ["Erp:RecoveryDemo"] = recoveryDemo.ToString(),
                    ["Logging:LogLevel:Default"] = "Warning"
                }));
        });

    protected WebApplicationFactory<WebEntryPoint> CreateWebApp(
        WebApplicationFactory<MockErpEntryPoint> erpApp, TimeProvider clock, Action<IWebHostBuilder>? configure = null) =>
        new WebApplicationFactory<WebEntryPoint>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("Authentication:Mode", "Demo");
            configure?.Invoke(builder);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ConnectionStrings:hubdb"] = hubConnection,
                    ["Erp:Url"] = "http://localhost/",
                    ["Logging:LogLevel:Default"] = "Warning"
                }));
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton(clock);
                services.AddSingleton<IStartupFilter, TestLoopback>();
                services.AddHttpClient<ErpClient>()
                    .ConfigurePrimaryHttpMessageHandler(() => erpApp.Server.CreateHandler());
            });
        });

    protected static PublishDispatcher CreateDispatcher(HttpClient erpApi, WebApplicationFactory<WebEntryPoint> app, TimeProvider clock) =>
        new(app.Services.GetRequiredService<IDbContextFactory<ReleaseDb>>(), new ErpClient(erpApi), clock,
            app.Services.GetRequiredService<ILogger<PublishDispatcher>>());

    protected sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan duration) => now += duration;
    }

    protected static async Task<ReleaseDetails> ImportAsync(HttpClient client, BomImport input, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync("/api/releases", input, ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ReleaseDetails>(cancellationToken: ct))!;
    }

    protected static async Task<ReleaseDetails> StatusAsync(HttpClient client, Guid id, CancellationToken ct) =>
        (await client.GetFromJsonAsync<ReleaseDetails>($"/api/releases/{id}", ct))!;

    protected static async Task<ErpReceipt[]> ReceiptsAsync(HttpClient client, CancellationToken ct) =>
        (await client.GetFromJsonAsync<ErpReceipt[]>($"api/assemblies/{DemoData.AssemblyId}/receipts", ct))!;

    private string ForDatabase(string name) => new NpgsqlConnectionStringBuilder(adminConnection) { Database = name }.ConnectionString;

    protected static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (container is not null)
        {
            await container.DisposeAsync();
        }
        else if (adminConnection is not null)
        {
            await using var postgres = new NpgsqlConnection(adminConnection);
            await postgres.OpenAsync();
            await ExecuteAsync(postgres, $"DROP DATABASE IF EXISTS {hubName} WITH (FORCE)", CancellationToken.None);
            await ExecuteAsync(postgres, $"DROP DATABASE IF EXISTS {erpName} WITH (FORCE)", CancellationToken.None);
        }
    }

    // TestServer has no TCP peer. Model a loopback client for the local demo.
    private sealed class TestLoopback : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, run) =>
            {
                context.Connection.RemoteIpAddress ??= IPAddress.Loopback;
                return run();
            });
            next(app);
        };
    }
}
