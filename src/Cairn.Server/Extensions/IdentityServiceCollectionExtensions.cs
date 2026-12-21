using System.Security.Claims;
using Cairn.Server.Data;
using Cairn.Server.Identity;
using Cairn.Server.Hosting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Validation.AspNetCore;
using static OpenIddict.Server.OpenIddictServerEvents;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Cairn.Server.Extensions;

internal static class IdentityServiceCollectionExtensions
{
    internal static void AddCairnIdentity(this IServiceCollection services, IConfiguration configuration)
    {
        var secure = McpAuthConstants.ConfiguredOrigin(configuration)?.StartsWith("https://", StringComparison.Ordinal) == true;
        services.AddHttpContextAccessor();
        services.AddSingleton<CanonicalOriginResolver>();
        services.AddSingleton<CanonicalUrlBuilder>();
        services.AddSingleton<BrowserCsrf>();
        services.AddSingleton<BrowserCookiePolicy>();
        services.AddScoped<AuthSessionPolicyService>();
        services.AddScoped<PairingCodes>();
        services.AddScoped<WebSessionIssuer>();
        services.AddSingleton<OidcTransactionCookie>();
        services.AddSingleton<IPersonalAuthStrategy, PersonalOidcService>();
        services.AddHttpClient(PersonalOidcService.ClientName, client =>
            {
                client.Timeout = TimeSpan.FromSeconds(10);
                client.MaxResponseContentBufferSize = 1024 * 1024;
            })
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ActivityHeadersPropagator = null
            });
        services.AddScoped<AuthorizationCatalog>();
        services.AddScoped<DeviceGrant>();
        services.AddScoped<BrowserAntiforgeryFilter>();
        services.AddScoped<IClaimsTransformation, DeviceTokenClaims>();
        services.AddAuthentication("cairn")
            .AddPolicyScheme("cairn", null, options => options.ForwardDefaultSelector = context =>
                context.Request.Headers.ContainsKey("Authorization")
                    ? OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme
                    : CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                options.Cookie.Name = BrowserCookieNames.Session;
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.CookieManager = new BrowserCookiePolicy.SessionCookieManager();
                options.SlidingExpiration = false;
                options.Events.OnRedirectToLogin = context => { context.Response.StatusCode = 401; return Task.CompletedTask; };
                options.Events.OnRedirectToAccessDenied = context => { context.Response.StatusCode = 403; return Task.CompletedTask; };
                options.Events.OnValidatePrincipal = async context =>
                {
                    var principal = context.Principal;
                    var db = context.HttpContext.RequestServices.GetRequiredService<CairnDbContext>();
                    var clock = context.HttpContext.RequestServices.GetRequiredService<TimeProvider>();
                    var ct = context.HttpContext.RequestAborted;
                    var origins = context.HttpContext.RequestServices.GetRequiredService<CanonicalOriginResolver>();
                    var auth = context.HttpContext.RequestServices.GetRequiredService<PersonalAuthOptions>();
                    var trustedOrigin = origins.ForRequest(context.Request) is not null;
                    var direct = auth.CanUseLoopback(context.Request, origins);
                    if (!Guid.TryParse(principal?.FindFirstValue("cairn_session_id"), out var sessionId)
                        || !trustedOrigin
                        || context.Request.Headers["Sec-Fetch-Site"].ToString() is "none" or "cross-site"
                        || !Guid.TryParse(principal?.FindFirstValue(ClaimTypes.NameIdentifier), out var ownerId)
                        || !await db.WebSessions.AnyAsync(session => session.Id == sessionId && session.UserId == ownerId
                            && (session.LoginMethod != "loopback" || direct)
                            && session.ExpiresAt > clock.GetUtcNow() && session.RevokedAt == null
                            && db.Owners.Any(owner => owner.Id == ownerId && owner.AuthVersion == session.AuthVersion), ct))
                        context.RejectPrincipal();
                };
            });
        services.AddOpenIddict()
            .AddCore(options => options.UseEntityFrameworkCore().UseDbContext<CairnDbContext>())
            .AddServer(options =>
            {
                var issuer = McpAuthConstants.ConfiguredOrigin(configuration)
                    ?? $"http://127.0.0.1:{configuration.GetValue("CAIRN_PORT", 18760)}";
                options.SetIssuer(new Uri(issuer + "/"));
                options.SetTokenEndpointUris("connect/token");
                options.AllowCustomFlow(PairingCodes.GrantType).AllowRefreshTokenFlow();
                options.SetRefreshTokenReuseLeeway(TimeSpan.FromSeconds(10));
                options.RegisterScopes(McpAuthConstants.ReadScope, McpAuthConstants.WriteScope, Scopes.OfflineAccess);
                options.UseReferenceAccessTokens().UseReferenceRefreshTokens();
                options.AddEventHandler<HandleTokenRequestContext>(handler => handler.UseScopedHandler<DeviceGrant>().SetOrder(100_000));
                options.AddEventHandler<ApplyTokenResponseContext>(handler => handler.UseScopedHandler<DeviceGrant>().SetOrder(int.MinValue + 100));
                DeviceSigningCertificate.Configure(options, configuration);
                var aspnet = options.UseAspNetCore();
                if (!secure) aspnet.DisableTransportSecurityRequirement();
            })
            .AddValidation(options =>
            {
                options.UseLocalServer();
                options.UseAspNetCore();
                options.EnableAuthorizationEntryValidation();
                options.EnableTokenEntryValidation();
            });
    }
}
