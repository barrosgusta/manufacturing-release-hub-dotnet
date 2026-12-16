using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using ReleaseHub.Web.Security;
using Xunit;
using static ReleaseHub.IntegrationTests.TestIdentityProvider;

namespace ReleaseHub.IntegrationTests;

public sealed class AuthenticationConfigurationTests
{
    [Theory]
    [InlineData(null, "Development", "Authentication:Mode")]
    [InlineData("Unknown", "Development", "Authentication:Mode")]
    [InlineData("Demo", "Production", "requires Development")]
    [InlineData("Entra", "Development", "Entra:TenantId")]
    [InlineData("Entra", "Production", "separate Entra registrations", Tenant, Portal, Portal)]
    [InlineData("Entra", "Production", "Entra:ClientSecret", Tenant, Portal, Api)]
    public void InvalidSettingsStopStartup(string? mode, string environment, string error,
        string? tenantId = null, string? portalId = null, string? apiId = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.Configuration["Authentication:Mode"] = mode;
        builder.Configuration["Entra:TenantId"] = tenantId;
        builder.Configuration["Entra:PortalClientId"] = portalId;
        builder.Configuration["Entra:ApiClientId"] = apiId;
        var exception = Assert.Throws<InvalidOperationException>(() => ReleaseAuthentication.Configure(builder));
        Assert.Contains(error, exception.Message);
    }
}
