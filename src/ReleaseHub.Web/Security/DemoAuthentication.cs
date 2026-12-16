using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace ReleaseHub.Web.Security;

internal sealed class DemoAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "LocalDemo";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var host = Request.Host.Host;
        var origin = Request.Headers.Origin;
        if (origin.Count > 0 && !string.Equals(origin, $"{Request.Scheme}://{Request.Host}", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(AuthenticateResult.NoResult());

        if (Context.Connection.RemoteIpAddress is not { } remote || !IPAddress.IsLoopback(remote) ||
            !(host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
              IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address)))
            return Task.FromResult(AuthenticateResult.NoResult());

        var identity = new ClaimsIdentity([
            new Claim(ClaimTypes.Name, DemoData.Reviewer),
            new Claim(ClaimTypes.Role, ReleaseAccess.Importer),
            new Claim(ClaimTypes.Role, ReleaseAccess.Operator),
            new Claim(ClaimTypes.Role, ReleaseAccess.Approver)
        ], SchemeName);
        return Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }
}
