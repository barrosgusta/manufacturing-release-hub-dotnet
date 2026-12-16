var builder = DistributedApplication.CreateBuilder(args);

IResourceBuilder<IResourceWithConnectionString> hub;
IResourceBuilder<IResourceWithConnectionString> erp;
if (builder.Configuration["ReleaseHub:UseLocalPostgres"] == "true")
{
    // scripts/aspire.sh has already created two disposable databases.
    hub = builder.AddConnectionString("hubdb");
    erp = builder.AddConnectionString("erpdb");
}
else
{
    var postgres = builder.AddPostgres("postgres").WithImageTag("18.7-trixie");
    hub = postgres.AddDatabase("hubdb", "release_hub");
    erp = postgres.AddDatabase("erpdb", "mock_erp");
}

var mock = builder.AddDotnetProject("mock-erp", "../ReleaseHub.MockErp/ReleaseHub.MockErp.csproj")
    .WithReference(erp).WaitFor(erp)
    .WithEnvironment("DOTNET_ENVIRONMENT", "Development")
    .WithEnvironment("Erp__FailFirstAck", "true")
    .WithEnvironment("Erp__RecoveryDemo", builder.Configuration["Erp:RecoveryDemo"] ?? "false")
    .WithHttpEndpoint()
    .WithHttpHealthCheck("/health");

var authMode = builder.Configuration["Authentication:Mode"] ?? "Demo";
var portal = builder.AddDotnetProject("portal", "../ReleaseHub.Web/ReleaseHub.Web.csproj")
    .WithReference(hub).WaitFor(hub)
    .WithEnvironment("DOTNET_ENVIRONMENT", "Development")
    .WithEnvironment("Authentication__Mode", authMode)
    .WithEnvironment("Erp__Url", mock.GetEndpoint("http")).WaitFor(mock);

if (authMode == "Entra")
{
    // Keep the local readiness probe independent of browser certificate trust.
    // In Entra mode the portal rejects HTTP everywhere except /health and /alive.
    portal.WithHttpsEndpoint(port: 7188)
        .WithHttpEndpoint(name: "readiness")
        .WithHttpHealthCheck("/health", endpointName: "readiness")
        .WithUrlForEndpoint("readiness", url =>
        {
            url.DisplayLocation = UrlDisplayLocation.DetailsOnly;
            url.Url = url.Url.TrimEnd('/') + "/health";
        });
}
else
{
    portal.WithHttpEndpoint().WithHttpHealthCheck("/health");
}

// The portal applies migrations before accepting requests.
builder.AddDotnetProject("worker", "../ReleaseHub.Worker/ReleaseHub.Worker.csproj")
    .WithReference(hub)
    .WithEnvironment("DOTNET_ENVIRONMENT", "Development")
    .WithEnvironment("Erp__Url", mock.GetEndpoint("http")).WaitFor(mock)
    .WithHttpEndpoint(env: "RELEASE_HUB_HEALTH_PORT")
    .WithHttpHealthCheck("/health")
    .WaitFor(portal);

builder.Build().Run();
