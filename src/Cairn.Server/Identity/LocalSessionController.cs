using System.Security.Claims;
using System.Text.Json.Serialization;
using Cairn.Server.Data;
using Cairn.Server.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Identity;

[ApiController, Route("v1/auth")]
public sealed class LocalSessionController(CairnDbContext db, PersonalAuthOptions auth,
    WebSessionIssuer sessions, PairingCodes codes, CanonicalUrlBuilder urls,
    CanonicalOriginResolver origins, BrowserCsrf csrf) : ControllerBase
{
    public sealed record PairingRequest(string TargetKind, string? DeviceName);
    public sealed record WebRedemption(string Code);
    public sealed record LanSettingsUpdate([property: JsonRequired] bool Enabled);

    private LanAccessState Lan => HttpContext.RequestServices.GetRequiredService<LanAccessState>();
    private ExternalAuthConfigurationResolver ExternalAuth => HttpContext.RequestServices.GetRequiredService<ExternalAuthConfigurationResolver>();

    [HttpGet("lan-settings")]
    public IActionResult GetLanSettings()
    {
        if (!User.HasClaim(claim => claim.Type == "cairn_session_id")) return Forbid();
        Response.Headers.CacheControl = "no-store";
        return Ok(Lan.Read());
    }

    [HttpPut("lan-settings")]
    public IActionResult UpdateLanSettings(LanSettingsUpdate request)
    {
        if (!User.HasClaim(claim => claim.Type == "cairn_session_id")) return Forbid();
        Response.Headers.CacheControl = "no-store";
        if (Lan.HostManaged)
            return Conflict(new { error = "lan_host_managed", message = "局域网访问由服务端配置管理。" });
        return Ok(Lan.Update(request.Enabled));
    }

    [HttpGet("config"), PublicSurface]
    public async Task<IActionResult> Config(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        var resolved = await ExternalAuth.ResolveAsync(ct);
        var canonicalOrigin = urls.Origin;
        var requestOrigin = origins.ForRequest(Request);
        var hasLegacyOidc = auth.Oidc is not null;
        var providers = requestOrigin is null || canonicalOrigin.Length == 0
            ? []
            : resolved.PublicProviders.Select(provider =>
            {
                var path = provider.HostManaged
                    ? OidcRequest.LoginPath
                    : $"/v1/auth/oidc/providers/{provider.Slug}/login";
                var loginUrl = string.Equals(requestOrigin, canonicalOrigin, StringComparison.Ordinal)
                    ? path
                    : canonicalOrigin + path;
                return new
                {
                    slug = provider.Slug,
                    kind = provider.Kind,
                    displayName = provider.DisplayName,
                    loginUrl
                };
            }).ToArray();
        var compatProvider = hasLegacyOidc
            ? null
            : resolved.PublicProviders.FirstOrDefault(p => p.Kind is ExternalAuthConstants.KindGoogle or ExternalAuthConstants.KindOidc);
        var compatOidcEnabled = hasLegacyOidc || compatProvider is not null;
        var compatMode = compatOidcEnabled ? nameof(PersonalAuthMode.PersonalOidc) : auth.Mode.ToString();
        var oidcLoginUrl = !compatOidcEnabled || requestOrigin is null || canonicalOrigin.Length == 0 ? null
            : hasLegacyOidc
                ? (string.Equals(requestOrigin, canonicalOrigin, StringComparison.Ordinal) ? OidcRequest.LoginPath : canonicalOrigin + OidcRequest.LoginPath)
                : (string.Equals(requestOrigin, canonicalOrigin, StringComparison.Ordinal)
                    ? $"/v1/auth/oidc/providers/{compatProvider!.Slug}/login"
                    : $"{canonicalOrigin}/v1/auth/oidc/providers/{compatProvider!.Slug}/login");
        return Ok(new
        {
            instanceId = HttpContext.RequestServices.GetRequiredService<ServerInstanceSettings>().InstanceId,
            mode = compatMode,
            oidcEnabled = compatOidcEnabled,
            oidcLoginUrl,
            externalAuthConfigured = resolved.ExternalAuthConfigured,
            externalAuthEnabled = resolved.ExternalAuthConfigured,
            deviceBrowserLoginEnabled = resolved.PublicProviders.Count > 0,
            providers,
            paired = User.HasClaim(claim => claim.Type == "cairn_session_id"),
            autoLoopbackBootstrap = resolved.CanAutoLoopback(Request, origins),
            loopbackBootstrap = resolved.CanUseLoopback(Request, origins),
            refreshAvailable = Request.Cookies.ContainsKey(BrowserCookieNames.Refresh),
            canonicalOrigin,
            lanHttpEnabled = Lan.EffectiveLanHttpEnabled,
            demoStudioEnabled = HttpContext.RequestServices.GetRequiredService<IConfiguration>()
                .GetValue("CAIRN_DEMO_STUDIO_ENABLED", false)
        });
    }

    [HttpGet("bootstrap"), PublicSurface, EnableRateLimiting("auth")]
    public async Task<IActionResult> Bootstrap(CancellationToken ct)
    {
        if (!await CanBootstrapAsync(ct) || Request.Headers["Sec-Fetch-Site"] != "same-origin") return Unauthorized();
        if (User.HasClaim(claim => claim.Type == "cairn_session_id"))
        {
            Response.Headers.CacheControl = "no-store";
            return Ok(new { csrfToken = csrf.Issue(HttpContext) });
        }

        var owner = await db.Owners.SingleAsync(ct);
        var (session, secret) = await sessions.CreateAsync(owner, "loopback", Request.Headers.UserAgent, ct);
        return Ok(new { csrfToken = await sessions.WriteCookiesAsync(HttpContext, session, secret) });
    }

    [HttpPost("pairing-codes"), EnableRateLimiting("auth")]
    public async Task<IActionResult> Issue(PairingRequest request, CancellationToken ct)
    {
        if (!User.HasClaim(claim => claim.Type == "cairn_session_id")) return Forbid();
        try
        {
            Response.Headers.CacheControl = "no-store";
            return StatusCode(201, await codes.IssueAsync(request.TargetKind, request.DeviceName, urls.Origin, ct));
        }
        catch (ArgumentException error) { return BadRequest(new { error = error.Message }); }
    }

    [HttpGet("csrf"), PublicSurface]
    public IActionResult Csrf()
    {
        if (origins.ForRequest(Request) is null || Request.Headers["Sec-Fetch-Site"] != "same-origin") return Forbid();
        Response.Headers.CacheControl = "no-store";
        return Ok(new { csrfToken = csrf.Issue(HttpContext) });
    }

    [HttpPost("pairing-codes/redeem-web"), PublicSurface, EnableRateLimiting("auth"), RequestSizeLimit(4096)]
    public async Task<IActionResult> Redeem(WebRedemption request, CancellationToken ct)
    {
        if (Request.Headers.ContainsKey("Authorization")) return Forbid();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (await codes.ClaimAsync(request.Code, "web", null, ct) is not { } claim) return Unauthorized();
        var (session, secret) = await sessions.CreateAsync(claim.Owner, "pairing", Request.Headers.UserAgent, ct);
        await transaction.CommitAsync(ct);
        return Ok(new { csrfToken = await sessions.WriteCookiesAsync(HttpContext, session, secret) });
    }

    [HttpPost("refresh"), PublicSurface, EnableRateLimiting("auth")]
    public async Task<IActionResult> Refresh(CancellationToken ct)
    {
        if (Request.Headers.ContainsKey("Authorization")) return Forbid();
        if (await sessions.RefreshAsync(Request.Cookies[BrowserCookieNames.Refresh], ct) is not { } refreshed)
            return Unauthorized();
        var token = await sessions.WriteCookiesAsync(HttpContext, refreshed.Session, refreshed.Secret, issueCsrf: false);
        return Ok(new { csrfToken = token });
    }

    [HttpPost("logout")]
    public async Task<IActionResult> Logout(CancellationToken ct)
    {
        if (!Guid.TryParse(User.FindFirstValue("cairn_session_id"), out var id)) return Forbid();
        await HttpContext.RequestServices.GetRequiredService<AuthorizationCatalog>().RevokeWebAsync(id, ct);
        await WebSessionIssuer.ClearCookiesAsync(HttpContext);
        HttpContext.RequestServices.GetRequiredService<OidcTransactionCookie>().DeleteAll(HttpContext);
        Response.Headers.CacheControl = "no-store";
        return NoContent();
    }

    private Task<bool> CanBootstrapAsync(CancellationToken ct) => ExternalAuth.CanUseLoopbackAsync(Request, origins, ct);
}
