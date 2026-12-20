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
    CanonicalOriginResolver origins, BrowserCsrf csrf, TimeProvider clock) : ControllerBase
{
    public sealed record PairingRequest(string TargetKind, string? DeviceName);
    public sealed record WebRedemption(string Code);
    public sealed record LanSettingsUpdate([property: JsonRequired] bool Enabled);

    private LanAccessState Lan => HttpContext.RequestServices.GetRequiredService<LanAccessState>();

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
    public IActionResult Config()
    {
        Response.Headers.CacheControl = "no-store";
        var canonicalOrigin = urls.Origin;
        var requestOrigin = auth.Oidc is null ? null : origins.ForRequest(Request);
        var oidcLoginUrl = requestOrigin is null || canonicalOrigin.Length == 0 ? null
            : string.Equals(requestOrigin, canonicalOrigin, StringComparison.Ordinal) ? OidcRequest.LoginPath
            : canonicalOrigin + OidcRequest.LoginPath;
        return Ok(new
        {
            instanceId = HttpContext.RequestServices.GetRequiredService<ServerInstanceSettings>().InstanceId,
            mode = auth.Mode.ToString(),
            oidcEnabled = auth.Oidc is not null,
            oidcLoginUrl,
            paired = User.HasClaim(claim => claim.Type == "cairn_session_id"),
            loopbackBootstrap = CanBootstrap(),
            refreshAvailable = Request.Cookies.ContainsKey(BrowserCookieNames.Refresh),
            canonicalOrigin,
            lanHttpEnabled = Lan.EffectiveLanHttpEnabled
        });
    }

    [HttpGet("bootstrap"), PublicSurface, EnableRateLimiting("auth")]
    public async Task<IActionResult> Bootstrap(CancellationToken ct)
    {
        if (!CanBootstrap() || Request.Headers["Sec-Fetch-Site"] != "same-origin") return Unauthorized();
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
        await db.WebSessions.Where(row => row.Id == id && row.RevokedAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.RevokedAt, clock.GetUtcNow()), ct);
        await WebSessionIssuer.ClearCookiesAsync(HttpContext);
        if (auth.Oidc is not null) HttpContext.RequestServices.GetRequiredService<OidcTransactionCookie>().Delete(HttpContext);
        Response.Headers.CacheControl = "no-store";
        return NoContent();
    }

    private bool CanBootstrap() => auth.CanUseLoopback(Request, origins);
}
