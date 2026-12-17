using System.Net;
using System.Net.NetworkInformation;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace ReleaseHub.Web.Security;

internal sealed class DemoAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger, UrlEncoder encoder, IConfiguration configuration)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "LocalDemo";

    // Docker NAT can replace the loopback peer with the bridge gateway. Only the
    // loopback-published Compose demo opts in. Never trust an entire subnet or headers.
    private static readonly Lazy<IPAddress[]> Gateways = new(() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().GatewayAddresses)
            .Select(g => g.Address).ToArray());

    private bool IsLocalPeer(IPAddress remote) => IPAddress.IsLoopback(remote) ||
        (configuration.GetValue<bool>("Authentication:AllowDockerGateway") &&
         configuration.GetValue<bool>("DOTNET_RUNNING_IN_CONTAINER") &&
         Gateways.Value.Contains(remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote));

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var host = Request.Host.Host;
        var origin = Request.Headers.Origin;
        if (origin.Count > 0 && !string.Equals(origin, $"{Request.Scheme}://{Request.Host}", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(AuthenticateResult.NoResult());

        if (Context.Connection.RemoteIpAddress is not { } remote || !IsLocalPeer(remote) ||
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
