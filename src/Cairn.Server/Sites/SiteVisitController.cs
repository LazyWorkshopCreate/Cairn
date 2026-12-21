using System.Security.Claims;
using Cairn.Server.Data;
using Cairn.Server.Identity;
using Cairn.Server.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Sites;

[ApiController]
public sealed class SiteVisitController(CairnDbContext db, SiteAccessService access,
    SiteHostPolicy hostPolicy, TimeProvider clock) : ControllerBase
{
    [Authorize]
    [HttpPost("v1/sites/{siteId:guid}/visit")]
    [Cairn.Server.Identity.BrowserAntiforgery]
    public async Task<IActionResult> Issue(Guid siteId, CancellationToken cancellationToken)
    {
        var userId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var (site, role) = await access.ResolveAsync(siteId, userId, cancellationToken);
        if (site is null || role < WorkspaceRole.ReadOnly)
            return NotFound();
        var user = await db.Owners.AsNoTracking().SingleOrDefaultAsync(item => item.Id == userId, cancellationToken);
        if (user is null) return NotFound();
        var token = SiteBrowserAccess.NewToken();
        db.SiteAccessTickets.Add(new SiteAccessTicket
        {
            SiteId = siteId, UserId = userId, TokenHash = SiteBrowserAccess.Hash(token)!,
            AuthVersion = user.AuthVersion, WebSessionAuthorized = !McpAuthConstants.HasDeviceAuthMethod(User),
            SecurityStamp = string.Empty,
            ExpiresAt = clock.GetUtcNow().AddMinutes(2)
        });
        await db.SaveChangesAsync(cancellationToken);
        Response.Headers.CacheControl = "no-store";
        var ticketPath = $"_auth?ticket={Uri.EscapeDataString(token)}";
        if (hostPolicy.BaseUrl is null)
            return Ok(new { url = $"/s/{siteId:D}/{ticketPath}" });
        var baseUri = hostPolicy.WildcardEnabled
            ? hostPolicy.BuildDefaultSiteUri(siteId)
            : new Uri(hostPolicy.BaseUrl, $"s/{siteId:D}/");
        var url = new Uri(baseUri, ticketPath);
        return Ok(new { url = url.AbsoluteUri });
    }

    [HttpGet("s/{siteId:guid}/_auth"), Cairn.Server.Hosting.PublicSurface]
    public Task<IActionResult> Redeem(Guid siteId, [FromQuery] string? ticket,
        CancellationToken cancellationToken)
    {
        if (hostPolicy.BaseUrl is not null && !hostPolicy.MatchesApex(Request))
            return Task.FromResult<IActionResult>(NotFound());
        return RedeemTicketCoreAsync(siteId, ticket, subdomain: false, next: null, cancellationToken);
    }

    [HttpGet("/_site-host/_auth"), Cairn.Server.Hosting.PublicSurface]
    public Task<IActionResult> RedeemSubdomain([FromQuery] string? ticket, [FromQuery] string? next,
        CancellationToken cancellationToken)
    {
        if (!hostPolicy.TryMatchSubdomain(Request, out var label) || !Guid.TryParseExact(label, "D", out var siteId))
            return Task.FromResult<IActionResult>(NotFound());
        return RedeemTicketCoreAsync(siteId, ticket, subdomain: true, next, cancellationToken);
    }

    private async Task<IActionResult> RedeemTicketCoreAsync(Guid siteId, string? ticket, bool subdomain,
        string? next, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        var hash = SiteBrowserAccess.Hash(ticket);
        if (hash is null) return NotFound();
        var now = clock.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var record = await db.SiteAccessTickets.AsNoTracking().SingleOrDefaultAsync(item =>
            item.TokenHash == hash && item.SiteId == siteId && item.ExpiresAt > now
            && item.ConsumedAt == null, cancellationToken);
        if (record is null) return NotFound();
        var user = await db.Owners.AsNoTracking().SingleOrDefaultAsync(item => item.Id == record.UserId, cancellationToken);
        if (user is null || user.AuthVersion != record.AuthVersion)
            return NotFound();
        var (site, role) = await access.ResolveAsync(siteId, user.Id, cancellationToken);
        if (site is null || role < WorkspaceRole.ReadOnly)
            return NotFound();
        var changed = await db.SiteAccessTickets.Where(item => item.Id == record.Id && item.ConsumedAt == null
                && item.ExpiresAt > now)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.ConsumedAt, now), cancellationToken);
        if (changed != 1) return NotFound();
        var sessionToken = SiteBrowserAccess.NewToken();
        db.SiteBrowserSessions.Add(new SiteBrowserSession
        {
            SiteId = siteId, UserId = user.Id, TokenHash = SiteBrowserAccess.Hash(sessionToken)!,
            WebSessionAuthorized = record.WebSessionAuthorized,
            AuthVersion = user.AuthVersion, SecurityStamp = string.Empty, ExpiresAt = now.AddHours(8)
        });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        var opaque = !subdomain && BrowserCookiePolicy.CanUseOpaqueSubresourceCookie(Request);
        Response.Cookies.Append(SiteBrowserAccess.CookieName(siteId), sessionToken, new CookieOptions
        {
            HttpOnly = true,
            Secure = subdomain ? BrowserCookiePolicy.Secure(Request) : opaque,
            SameSite = opaque ? SameSiteMode.None : SameSiteMode.Lax,
            Path = subdomain ? "/" : $"/s/{siteId:D}/",
            Expires = now.AddHours(8)
        });
        Response.Headers.Location = subdomain ? SanitizeNextPath(next) : $"/s/{siteId:D}/";
        return StatusCode(StatusCodes.Status303SeeOther);
    }

    internal static string SanitizeNextPath(string? next)
    {
        if (string.IsNullOrWhiteSpace(next)) return "/";
        var trimmed = next.Trim();
        if (trimmed.Length > 500
            || !trimmed.StartsWith('/')
            || trimmed.StartsWith("//", StringComparison.Ordinal)
            || trimmed.Contains('\\')
            || trimmed.Any(char.IsControl))
        {
            return "/";
        }
        return trimmed;
    }
}
