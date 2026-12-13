using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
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

public sealed class PublishRecoveryTests : IAsyncLifetime
{
    private PostgreSqlContainer? container;
    private string? adminConnection;
    private readonly string hubName = "hub_" + Guid.NewGuid().ToString("N");
    private readonly string erpName = "erp_" + Guid.NewGuid().ToString("N");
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

    [Fact]
    public async Task RetryAfterErpCommitPublishesOnlyOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        using var erpApp = CreateErpApp(failFirstAck: true);
        using var erpApi = erpApp.CreateClient();
        var clock = new TestClock();
        using var webApp = CreateWebApp(erpApp, clock);
        using var webApi = webApp.CreateClient();
        var input = BomPlanner.Read(DemoData.ImportJson);
        var release = await ImportAsync(webApi, input, ct);
        Assert.Contains(release.Plan.Changes, change => change is { Kind: "Preserve", After.Id: "M-01" });
        Assert.Empty(await ReceiptsAsync(erpApi, ct));

        using var approved = await webApi.PostAsync($"/api/releases/{release.Id}/approval", null, ct);
        Assert.Equal(HttpStatusCode.Accepted, approved.StatusCode);
        using var repeatedApproval = await webApi.PostAsync($"/api/releases/{release.Id}/approval", null, ct);
        Assert.Equal(HttpStatusCode.Accepted, repeatedApproval.StatusCode);

        var dispatcher = CreateDispatcher(erpApi, webApp, clock);
        var claims = await Task.WhenAll(dispatcher.DispatchNextAsync(ct), dispatcher.DispatchNextAsync(ct));
        Assert.Single(claims, claimed => claimed);
        var firstReceipt = Assert.Single(await ReceiptsAsync(erpApi, ct));
        Assert.Equal(release.Id, firstReceipt.ReleaseId);
        Assert.Equal(2, firstReceipt.Version);

        var waiting = await StatusAsync(webApi, release.Id, ct);
        Assert.Equal("Pending", waiting.Status);
        var firstAttempt = Assert.Single(waiting.Attempts);
        Assert.Equal("Retry scheduled", firstAttempt.Outcome);
        Assert.Contains("503", firstAttempt.Detail);
        Assert.False(await dispatcher.DispatchNextAsync(ct));

        clock.Advance(TimeSpan.FromSeconds(3));
        // Constructing a new dispatcher exercises the persisted job, not a retry
        // timer or attempt counter held by the previous dispatcher.
        Assert.True(await CreateDispatcher(erpApi, webApp, clock).DispatchNextAsync(ct));
        var published = await StatusAsync(webApi, release.Id, ct);
        Assert.Equal("Published", published.Status);
        Assert.Equal(2, published.ErpVersion);
        Assert.Equal(new[] { "Retry scheduled", "Published" }, published.Attempts.Select(x => x.Outcome));
        Assert.Equal(firstReceipt, Assert.Single(await ReceiptsAsync(erpApi, ct)));

        var actual = await erpApi.GetFromJsonAsync<ErpAssembly>($"api/assemblies/{DemoData.AssemblyId}", ct);
        Assert.NotNull(actual);
        Assert.Equal(2, actual.Version);
        Assert.Contains(actual.Lines, line => line is { Id: "M-01", PartNumber: "SAFETY-TAG", Quantity: 1, ManagedByImport: false });
        Assert.Contains(actual.Lines, line => line is { Id: "L-04", ParentId: "L-03" });
        Assert.DoesNotContain(actual.Lines, line => line.Id == "L-02");
        Assert.False(await dispatcher.DispatchNextAsync(ct));
    }

    [Fact]
    public async Task RetryKeepsTheOriginalApprovalTraceAndCountsOneErpCommit()
    {
        var ct = TestContext.Current.CancellationToken;
        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == ReleaseTelemetry.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Enqueue
        };
        ActivitySource.AddActivityListener(listener);

        var counts = new ConcurrentDictionary<string, long>();
        using var metrics = new MeterListener();
        metrics.InstrumentPublished = (instrument, observer) =>
        {
            if (instrument.Meter.Name == ReleaseTelemetry.Name)
                observer.EnableMeasurementEvents(instrument);
        };
        metrics.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            foreach (var tag in tags)
                Assert.Equal("outcome", tag.Key);
            counts.AddOrUpdate(instrument.Name, value, (_, total) => total + value);
        });
        metrics.Start();

        using var erpApp = CreateErpApp(failFirstAck: true);
        using var erpApi = erpApp.CreateClient();
        var clock = new TestClock();
        using var webApp = CreateWebApp(erpApp, clock);
        using var webApi = webApp.CreateClient();
        var release = await ImportAsync(webApi, BomPlanner.Read(DemoData.ImportJson), ct);
        using var approved = await webApi.PostAsync($"/api/releases/{release.Id}/approval", null, ct);
        using var duplicate = await webApi.PostAsync($"/api/releases/{release.Id}/approval", null, ct);
        Assert.Equal(HttpStatusCode.Accepted, approved.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, duplicate.StatusCode);

        Assert.True(await CreateDispatcher(erpApi, webApp, clock).DispatchNextAsync(ct));
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.True(await CreateDispatcher(erpApi, webApp, clock).DispatchNextAsync(ct));

        var producer = Assert.Single(spans, span => span.GetTagItem("publish.enqueued") is true);
        Assert.Equal("release.approve", producer.OperationName);
        var attempts = spans.Where(span => span.OperationName == "publish.attempt").ToArray();
        Assert.Equal(new[] { "Retry scheduled", "Published" }, attempts.Select(x => x.GetTagItem("publish.outcome")));
        Assert.All(attempts, span =>
        {
            Assert.Equal(producer.TraceId, span.TraceId);
            Assert.Equal(producer.SpanId, span.ParentSpanId);
            Assert.Equal(release.Id.ToString(), span.GetTagItem("release.id"));
        });
        Assert.Equal(1, counts["releasehub.imports"]);
        Assert.Equal(1, counts["releasehub.approvals"]);
        Assert.Equal(2, counts["releasehub.publish.attempts"]);
        Assert.Equal(1, counts["releasehub.erp.commits"]);
        Assert.Equal(1, counts["releasehub.erp.replays"]);
        Assert.Equal(release.Id, Assert.Single(await ReceiptsAsync(erpApi, ct)).ReleaseId);
    }

    [Fact]
    public async Task ReadinessChecksTheServicesOwnDatabaseWhileLivenessStaysAvailable()
    {
        var ct = TestContext.Current.CancellationToken;
        // Keep the intentional connection failure out of the test runner's error output.
        using var factory = CreateErpApp(failFirstAck: false);
        using var erpApp = factory.WithWebHostBuilder(host => host.ConfigureLogging(logs => logs.ClearProviders()));
        using var erpApi = erpApp.CreateClient();
        using var webApp = CreateWebApp(erpApp, new TestClock());
        using var webApi = webApp.CreateClient();
        Assert.Equal("Healthy", await webApi.GetStringAsync("/health", ct));
        Assert.Equal("Healthy", await erpApi.GetStringAsync("/health", ct));

        // Only remove the randomly named disposable ERP database created by this test.
        await using var postgres = new NpgsqlConnection(adminConnection);
        await postgres.OpenAsync(ct);
        await ExecuteAsync(postgres, $"DROP DATABASE {erpName} WITH (FORCE)", ct);
        using var readiness = await erpApi.GetAsync("/health", ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, readiness.StatusCode);
        Assert.Equal("Healthy", await erpApi.GetStringAsync("/alive", ct));
        Assert.Equal("Healthy", await webApi.GetStringAsync("/health", ct));
    }

    [Fact]
    public async Task WorkerInterruptionAfterCommitReplaysTheExpiredLease()
    {
        var ct = TestContext.Current.CancellationToken;
        using var erpApp = CreateErpApp(failFirstAck: false);
        using var erpApi = erpApp.CreateClient();
        var clock = new TestClock();
        using var webApp = CreateWebApp(erpApp, clock);
        using var webApi = webApp.CreateClient();
        var release = await ImportAsync(webApi, BomPlanner.Read(DemoData.ImportJson), ct);
        using var approved = await webApi.PostAsync($"/api/releases/{release.Id}/approval", null, ct);
        Assert.Equal(HttpStatusCode.Accepted, approved.StatusCode);

        using var stoppedWorker = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var lostReply = new HttpClient(new StopAfterCommit(erpApp.Server.CreateHandler(), stoppedWorker))
        {
            BaseAddress = erpApi.BaseAddress
        };
        var interrupted = CreateDispatcher(lostReply, webApp, clock);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => interrupted.DispatchNextAsync(stoppedWorker.Token));
        var committed = Assert.Single(await ReceiptsAsync(erpApi, ct));
        Assert.Equal(release.Id, committed.ReleaseId);
        Assert.Equal("Publishing", (await StatusAsync(webApi, release.Id, ct)).Status);

        var recovered = CreateDispatcher(erpApi, webApp, clock);
        Assert.False(await recovered.DispatchNextAsync(ct));
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.True(await recovered.DispatchNextAsync(ct));

        var published = await StatusAsync(webApi, release.Id, ct);
        Assert.Equal("Published", published.Status);
        Assert.Equal(committed.Version, published.ErpVersion);
        Assert.Equal(new[] { "Lease expired", "Published" }, published.Attempts.Select(x => x.Outcome));
        Assert.Equal(committed, Assert.Single(await ReceiptsAsync(erpApi, ct)));
    }

    [Fact]
    public async Task ExhaustedAcknowledgementRetriesReconcileWithoutPublishingAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        using var erpApp = CreateErpApp(failFirstAck: false);
        using var erpApi = erpApp.CreateClient();
        var clock = new TestClock();
        using var webApp = CreateWebApp(erpApp, clock);
        using var webApi = webApp.CreateClient();
        var release = await ImportAsync(webApi, BomPlanner.Read(DemoData.ImportJson), ct);
        using var approved = await webApi.PostAsync($"/api/releases/{release.Id}/approval", null, ct);
        Assert.Equal(HttpStatusCode.Accepted, approved.StatusCode);

        var outages = new LoseAcknowledgements(erpApp.Server.CreateHandler());
        using var client = new HttpClient(outages) { BaseAddress = erpApi.BaseAddress };
        var dispatcher = CreateDispatcher(client, webApp, clock);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            Assert.True(await dispatcher.DispatchNextAsync(ct));
            clock.Advance(TimeSpan.FromSeconds(20));
        }

        var committed = Assert.Single(await ReceiptsAsync(erpApi, ct));
        Assert.Equal(release.Id, committed.ReleaseId);
        var uncertain = await StatusAsync(webApi, release.Id, ct);
        Assert.Equal("NeedsReconciliation", uncertain.Status);
        Assert.Null(uncertain.ErpVersion);
        Assert.Equal("Outcome unconfirmed", uncertain.Attempts[^1].Outcome);
        Assert.Equal(5, uncertain.Attempts.Count);

        var recovered = CreateDispatcher(client, webApp, clock);
        Assert.True(await recovered.DispatchNextAsync(ct));
        Assert.Equal("NeedsReconciliation", (await StatusAsync(webApi, release.Id, ct)).Status);
        Assert.False(await recovered.DispatchNextAsync(ct));
        Assert.Equal(1, outages.ReceiptChecks);

        clock.Advance(TimeSpan.FromSeconds(31));
        outages.ReceiptAvailable = true;
        Assert.True(await recovered.DispatchNextAsync(ct));

        var published = await StatusAsync(webApi, release.Id, ct);
        Assert.Equal("Published", published.Status);
        Assert.Equal(committed.Version, published.ErpVersion);
        Assert.NotNull(published.ReconciledAt);
        Assert.Equal(5, published.Attempts.Count);
        Assert.Equal(5, outages.PublishRequests);
        Assert.Equal(2, outages.ReceiptChecks);
        Assert.Equal(committed, Assert.Single(await ReceiptsAsync(erpApi, ct)));
    }

    [Fact]
    public async Task PreviewShowsTheExactQuantityInThePublishPlan()
    {
        var ct = TestContext.Current.CancellationToken;
        using var erpApp = CreateErpApp(failFirstAck: false);
        using var erpApi = erpApp.CreateClient();
        using var webApp = CreateWebApp(erpApp, new TestClock());
        using var webApi = webApp.CreateClient();
        var input = BomPlanner.Read(DemoData.ImportJson);
        var lines = input.Lines.Select(line => line.Id == "L-01"
            ? line with { Quantity = 2.0004m }
            : line).ToArray();
        var release = await ImportAsync(webApi, input with { Lines = lines }, ct);

        var planned = Assert.Single(release.Plan.Lines, line => line.Id == "L-01");
        Assert.Equal(2.0004m, planned.Quantity);
        var preview = await webApi.GetStringAsync($"/?release={release.Id}", ct);
        Assert.Contains("2.0004</td>", preview);
    }

    [Fact]
    public async Task ErpVersionChangeAfterPreviewBlocksStalePublish()
    {
        var ct = TestContext.Current.CancellationToken;
        using var erpApp = CreateErpApp(failFirstAck: false);
        using var erpApi = erpApp.CreateClient();
        var clock = new TestClock();
        using var webApp = CreateWebApp(erpApp, clock);
        using var webApi = webApp.CreateClient();
        var input = BomPlanner.Read(DemoData.ImportJson);
        var first = await ImportAsync(webApi, input, ct);
        var stale = await ImportAsync(webApi, input with { Revision = "R3" }, ct);
        var dispatcher = CreateDispatcher(erpApi, webApp, clock);

        using var initialApproval = await webApi.PostAsync($"/api/releases/{first.Id}/approval", null, ct);
        Assert.Equal(HttpStatusCode.Accepted, initialApproval.StatusCode);
        Assert.True(await dispatcher.DispatchNextAsync(ct));
        using var staleApproval = await webApi.PostAsync($"/api/releases/{stale.Id}/approval", null, ct);
        Assert.Equal(HttpStatusCode.Accepted, staleApproval.StatusCode);
        Assert.True(await dispatcher.DispatchNextAsync(ct));

        var failed = await StatusAsync(webApi, stale.Id, ct);
        Assert.Equal("Failed", failed.Status);
        Assert.Contains("ERP revision changed", failed.Error);
        Assert.Equal("Failed", Assert.Single(failed.Attempts).Outcome);
        Assert.Equal(first.Id, Assert.Single(await ReceiptsAsync(erpApi, ct)).ReleaseId);
    }

    private WebApplicationFactory<MockErpEntryPoint> CreateErpApp(bool failFirstAck) =>
        new WebApplicationFactory<MockErpEntryPoint>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ConnectionStrings:erpdb"] = erpConnection,
                    ["Erp:FailFirstAck"] = failFirstAck.ToString(),
                    ["Logging:LogLevel:Default"] = "Warning"
                }));
        });

    private WebApplicationFactory<WebEntryPoint> CreateWebApp(
        WebApplicationFactory<MockErpEntryPoint> erpApp, TimeProvider clock) =>
        new WebApplicationFactory<WebEntryPoint>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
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
                services.AddHttpClient<ErpClient>()
                    .ConfigurePrimaryHttpMessageHandler(() => erpApp.Server.CreateHandler());
            });
        });

    private static PublishDispatcher CreateDispatcher(HttpClient erpApi, WebApplicationFactory<WebEntryPoint> app, TimeProvider clock) =>
        new(app.Services.GetRequiredService<IDbContextFactory<ReleaseDb>>(), new ErpClient(erpApi), clock,
            app.Services.GetRequiredService<ILogger<PublishDispatcher>>());

    private static async Task<ReleaseDetails> ImportAsync(HttpClient client, BomImport input, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync("/api/releases", input, ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ReleaseDetails>(cancellationToken: ct))!;
    }

    private static async Task<ReleaseDetails> StatusAsync(HttpClient client, Guid id, CancellationToken ct) =>
        (await client.GetFromJsonAsync<ReleaseDetails>($"/api/releases/{id}", ct))!;

    private static async Task<ErpReceipt[]> ReceiptsAsync(HttpClient client, CancellationToken ct) =>
        (await client.GetFromJsonAsync<ErpReceipt[]>($"api/assemblies/{DemoData.AssemblyId}/receipts", ct))!;

    private string ForDatabase(string name) => new NpgsqlConnectionStringBuilder(adminConnection) { Database = name }.ConnectionString;

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken ct)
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

    private sealed class LoseAcknowledgements(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public int PublishRequests { get; private set; }
        public int ReceiptChecks { get; private set; }
        public bool ReceiptAvailable { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Post)
            {
                PublishRequests++;
                using var response = await base.SendAsync(request, ct);
                response.EnsureSuccessStatusCode();
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }

            ReceiptChecks++;
            return ReceiptAvailable
                ? await base.SendAsync(request, ct)
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private sealed class StopAfterCommit(HttpMessageHandler inner, CancellationTokenSource worker)
        : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var response = await base.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();
            await worker.CancelAsync();
            throw new OperationCanceledException(worker.Token);
        }
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan duration) => now += duration;
    }
}
