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
    .WithHttpEndpoint()
    .WithHttpHealthCheck("/health");

var portal = builder.AddDotnetProject("portal", "../ReleaseHub.Web/ReleaseHub.Web.csproj")
    .WithReference(hub).WaitFor(hub)
    .WithEnvironment("DOTNET_ENVIRONMENT", "Development")
    .WithEnvironment("Erp__Url", mock.GetEndpoint("http")).WaitFor(mock)
    .WithHttpEndpoint()
    .WithHttpHealthCheck("/health");

// The portal applies migrations before accepting requests.
builder.AddDotnetProject("worker", "../ReleaseHub.Worker/ReleaseHub.Worker.csproj")
    .WithReference(hub)
    .WithEnvironment("DOTNET_ENVIRONMENT", "Development")
    .WithEnvironment("Erp__Url", mock.GetEndpoint("http")).WaitFor(mock)
    .WithHttpEndpoint(env: "RELEASE_HUB_HEALTH_PORT")
    .WithHttpHealthCheck("/health")
    .WaitFor(portal);

builder.Build().Run();
