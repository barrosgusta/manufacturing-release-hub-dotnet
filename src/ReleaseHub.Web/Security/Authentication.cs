using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace ReleaseHub.Web.Security;

public sealed record ReleaseAuthentication(bool IsDemo)
{
    private const string Session = CookieAuthenticationDefaults.AuthenticationScheme;
    private const string Oidc = OpenIdConnectDefaults.AuthenticationScheme;

    public static ReleaseAuthentication Configure(WebApplicationBuilder builder)
    {
        var mode = builder.Configuration["Authentication:Mode"];
        var demo = mode switch
        {
            "Demo" when builder.Environment.IsDevelopment() => true,
            "Demo" => throw new InvalidOperationException("Demo authentication requires Development."),
            "Entra" => false,
            _ => throw new InvalidOperationException("Set Authentication:Mode to Entra or use a local demo launcher.")
        };

        if (demo)
        {
            builder.Services.AddAuthentication(DemoAuthentication.SchemeName)
                .AddScheme<AuthenticationSchemeOptions, DemoAuthentication>(DemoAuthentication.SchemeName, _ => { });
        }
        else
        {
            AddEntra(builder.Services, builder.Configuration.GetSection("Entra"));
        }

        builder.Services.AddAuthorization(options => ReleaseAccess.AddPolicies(options, demo));
        builder.Services.AddCascadingAuthenticationState();
        var auth = new ReleaseAuthentication(demo);
        builder.Services.AddSingleton(auth);
        return auth;
    }

    private static void AddEntra(IServiceCollection services, IConfiguration config)
    {
        Guid Identifier(string key) =>
            Guid.TryParse(config[key], out var id) && id != Guid.Empty ? id
                : throw new InvalidOperationException($"Set Entra:{key} to a non-empty GUID.");

        var tenant = Identifier("TenantId");
        var portal = Identifier("PortalClientId");
        var api = Identifier("ApiClientId");
        if (portal == api)
            throw new InvalidOperationException("Use separate Entra registrations for the portal and API.");
        var secret = config["ClientSecret"];
        if (string.IsNullOrWhiteSpace(secret))
            throw new InvalidOperationException("Set Entra:ClientSecret using a secret provider.");

        var authority = $"https://login.microsoftonline.com/{tenant:D}/v2.0";
        bool ValidSubject(ClaimsPrincipal? user) =>
            Guid.TryParse(user?.FindFirstValue("tid"), out var tid) && tid == tenant &&
            Guid.TryParse(user.FindFirstValue("oid"), out var oid) && oid != Guid.Empty;

        TokenValidationParameters Validation(Guid audience) => new()
        {
            ValidIssuer = authority,
            ValidAudience = audience.ToString("D"),
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            NameClaimType = "name",
            RoleClaimType = "roles",
            ClockSkew = TimeSpan.FromMinutes(1)
        };

        services.AddAuthentication(options =>
        {
            options.DefaultScheme = Session;
            options.DefaultChallengeScheme = Oidc;
            options.DefaultForbidScheme = Session;
        })
        .AddCookie(Session, options =>
        {
            options.Cookie.Name = "__Host-ReleaseHub";
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.SlidingExpiration = false;
            options.ExpireTimeSpan = TimeSpan.FromHours(1);
            options.AccessDeniedPath = "/access-denied";
        })
        .AddOpenIdConnect(Oidc, options =>
        {
            options.SignInScheme = Session;
            options.Authority = authority;
            options.ClientId = portal.ToString("D");
            options.ClientSecret = secret;
            options.ResponseType = OpenIdConnectResponseType.Code;
            options.UsePkce = true;
            options.MapInboundClaims = false;
            options.SaveTokens = false;
            options.CallbackPath = "/signin-oidc";
            options.SignedOutCallbackPath = "/signout-callback-oidc";
            options.SignedOutRedirectUri = "/signed-out";
            options.TokenValidationParameters = Validation(portal);
            options.Events.OnTokenValidated = context =>
            {
                if (!ValidSubject(context.Principal))
                    context.Fail("Expected an Entra user from the configured tenant.");
                return Task.CompletedTask;
            };
            options.Events.OnRemoteFailure = context =>
            {
                context.HandleResponse();
                context.Response.Redirect("/sign-in-failed");
                return Task.CompletedTask;
            };
        })
        .AddJwtBearer(options =>
        {
            options.Authority = authority;
            options.MapInboundClaims = false;
            options.IncludeErrorDetails = false;
            options.TokenValidationParameters = Validation(api);
            options.Events.OnTokenValidated = context =>
            {
                if (!ValidSubject(context.Principal))
                    context.Fail("Expected an Entra user from the configured tenant.");
                return Task.CompletedTask;
            };
        });
    }

    public void Use(WebApplication app)
    {
        if (!IsDemo)
        {
            // Trust one ingress hop for the original scheme only, before HTTPS checks and redirects.
            if (app.Configuration["Ingress:TrustedSubnet"] is { } subnet)
            {
                if (!System.Net.IPNetwork.TryParse(subnet, out var network) || network.PrefixLength == 0)
                    throw new InvalidOperationException("Set Ingress:TrustedSubnet to the ingress proxy CIDR.");

                var headers = new ForwardedHeadersOptions
                {
                    ForwardedHeaders = ForwardedHeaders.XForwardedProto,
                    ForwardLimit = 1
                };
                headers.KnownProxies.Clear();
                headers.KnownIPNetworks.Clear();
                headers.KnownIPNetworks.Add(network);
                app.UseForwardedHeaders(headers);
            }

            app.Use(async (context, next) =>
            {
                if (!context.Request.IsHttps && context.Request.Path.Value is not ("/health" or "/alive"))
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }
                await next();
            });

            app.MapPost("/auth/logout", async (HttpContext context, IAntiforgery antiforgery) =>
            {
                if (!context.Request.HasFormContentType || !await antiforgery.IsRequestValidAsync(context))
                    return Results.BadRequest();
                return Results.SignOut(new AuthenticationProperties { RedirectUri = "/signed-out" }, [Session, Oidc]);
            }).RequireAuthorization();
        }

        app.UseAuthentication();
        app.UseAuthorization();
    }
}
