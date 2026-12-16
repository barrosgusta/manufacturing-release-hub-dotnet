using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;

namespace ReleaseHub.Web.Security;

public static class ReleaseAccess
{
    public const string Viewer = "Release.Viewer";
    public const string Importer = "Release.Importer";
    public const string Approver = "Release.Approver";
    public const string Operator = "Release.Operator";
    public const string Read = "ReadRelease";
    public const string Import = "ImportRelease";
    public const string Approve = "ApproveRelease";
    public const string Recover = "RecoverPublication";
    public const string Api = "ReleaseApi";
    public const string Scope = "access_as_user";

    internal static void AddPolicies(AuthorizationOptions options, bool demo)
    {
        options.AddPolicy(Read, policy => policy.RequireAuthenticatedUser().RequireRole(Viewer, Importer, Approver, Operator));
        options.AddPolicy(Import, policy => policy.RequireAuthenticatedUser().RequireRole(Importer));
        options.AddPolicy(Approve, policy => policy.RequireAuthenticatedUser().RequireRole(Approver));
        options.AddPolicy(Recover, policy => policy.RequireAuthenticatedUser().RequireRole(Operator));
        options.AddPolicy(Api, policy =>
        {
            // The browser session is never a credential for Entra API requests.
            policy.AddAuthenticationSchemes(demo ? DemoAuthentication.SchemeName : JwtBearerDefaults.AuthenticationScheme);
            policy.RequireAuthenticatedUser();
            if (!demo)
                policy.RequireAssertion(context => context.User.FindAll("scp").Any(claim =>
                    claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(Scope, StringComparer.Ordinal)));
        });
    }

    public static ReleaseActor Actor(ClaimsPrincipal user, string policy)
    {
        if (user.Identity?.IsAuthenticated != true)
            throw new UnauthorizedAccessException();
        // The guided local demo simulates a handoff without accepting caller-supplied identities.
        if (user.Identity.AuthenticationType == DemoAuthentication.SchemeName)
            return policy switch
            {
                Import => new ReleaseActor("demo:alex", DemoData.Importer),
                Recover => new ReleaseActor("demo:riley", DemoData.Operator),
                _ => new ReleaseActor("demo:morgan", DemoData.Reviewer)
            };

        // Tenant and object ID are stable across portal and API registrations.
        var tenant = Guid.Parse(user.FindFirstValue("tid")!);
        var subject = Guid.Parse(user.FindFirstValue("oid")!);
        return new ReleaseActor($"{tenant:D}/{subject:D}", user.FindFirstValue("name") ?? "Entra user");
    }
}
