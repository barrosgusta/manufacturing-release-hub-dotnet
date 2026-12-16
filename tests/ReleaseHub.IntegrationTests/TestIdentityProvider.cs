using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace ReleaseHub.IntegrationTests;

// Replace only discovery and the provider's token endpoint. The application still runs
// the real OIDC, cookie, signature, issuer, audience, lifetime and authorization handlers.
internal sealed class TestIdentityProvider : IDisposable
{
    public const string Tenant = "f211487c-77d1-4089-8cbf-414960ee4939";
    public const string Portal = "5146f6d0-34c2-4aaa-8ff9-04047555b212";
    public const string Api = "60560c0b-1fe1-4f18-a308-bdb38c42ec93";
    public const string Engineer = "311873db-b802-41c9-b4f0-010507074cbc";
    public const string Reviewer = "09f4037e-2389-47ce-aa73-f352ba0fd578";
    private const string Issuer = $"https://login.microsoftonline.com/{Tenant}/v2.0";
    private readonly RSA key = RSA.Create(2048);
    private readonly string secret = Guid.NewGuid().ToString("N");
    private readonly Dictionary<string, string> codes = [];

    public void Configure(IWebHostBuilder builder)
    {
        builder.UseSetting("Authentication:Mode", "Entra")
            .UseSetting("Entra:TenantId", Tenant)
            .UseSetting("Entra:PortalClientId", Portal)
            .UseSetting("Entra:ApiClientId", Api)
            .UseSetting("Entra:ClientSecret", secret);
        var metadata = new OpenIdConnectConfiguration
        {
            Issuer = Issuer,
            AuthorizationEndpoint = "https://issuer.test/authorize",
            EndSessionEndpoint = "https://issuer.test/logout",
            TokenEndpoint = "https://issuer.test/token",
            SigningKeys = { new RsaSecurityKey(key.ExportParameters(false)) { KeyId = "local" } }
        };
        var configuration = new StaticConfigurationManager<OpenIdConnectConfiguration>(metadata);
        builder.ConfigureTestServices(services =>
        {
            services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme,
                options => options.ConfigurationManager = configuration);
            services.Configure<OpenIdConnectOptions>(OpenIdConnectDefaults.AuthenticationScheme, options =>
            {
                options.ConfigurationManager = configuration;
                options.BackchannelHttpHandler = new TokenEndpoint(codes);
            });
        });
    }

    public string Token(string? role, string user = Engineer, string? scope = "access_as_user",
        string audience = Api, string tenant = Tenant, string issuer = Issuer, bool expired = false,
        string? nonce = null, string? additionalRole = null)
    {
        var now = DateTime.UtcNow;
        var claims = new Dictionary<string, object>
        {
            ["sub"] = "subject-" + user,
            ["oid"] = user,
            ["tid"] = tenant,
            ["name"] = user == Reviewer ? "Test Reviewer" : "Test Engineer"
        };
        if (role is not null) claims["roles"] = additionalRole is null ? new[] { role } : new[] { role, additionalRole };
        if (scope is not null) claims["scp"] = scope;
        if (nonce is not null) claims["nonce"] = nonce;
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Claims = claims,
            IssuedAt = now.AddMinutes(-10),
            NotBefore = now.AddMinutes(-10),
            Expires = now.AddMinutes(expired ? -5 : 10),
            SigningCredentials = new SigningCredentials(new RsaSecurityKey(key) { KeyId = "local" },
                SecurityAlgorithms.RsaSha256)
        });
    }

    public FormUrlEncodedContent Callback(Uri challenge, string? role, string tenant = Tenant)
    {
        var query = QueryHelpers.ParseQuery(challenge.Query);
        var code = Guid.NewGuid().ToString("N");
        codes[code] = Token(role, Reviewer, scope: null, audience: Portal, tenant: tenant, nonce: query["nonce"]);
        return new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["code"] = code,
            ["state"] = query["state"].ToString()
        });
    }

    private sealed class TokenEndpoint(Dictionary<string, string> codes) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(ct));
            if (request.RequestUri?.AbsoluteUri != "https://issuer.test/token" ||
                !form.ContainsKey("code_verifier") || !codes.Remove(form["code"].ToString(), out var token))
                return new HttpResponseMessage(HttpStatusCode.BadRequest);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { id_token = token, access_token = "unused", token_type = "Bearer" })
            };
        }
    }

    public void Dispose() => key.Dispose();
}
