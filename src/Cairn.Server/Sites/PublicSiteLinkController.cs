using System.Net;
using Cairn.Server.Audit;
using Cairn.Server.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Sites;

[ApiController, Cairn.Server.Hosting.PublicSurface]

[Route("p/{slug}")]
public sealed class PublicSiteLinkController(CairnDbContext db, SiteHostPolicy hostPolicy,
    SitePublicLinkAccess publicAccess, TimeProvider clock) : ControllerBase
{
    [HttpGet]

    public async Task<IActionResult> Open(string slug, CancellationToken cancellationToken)
    {
        var link = await ActiveLink(slug, cancellationToken);
        if (link is null) return NotFound();
        SetPrivateHeaders(link.SiteId);
        if (link.CodeHash is not null) return CodeForm(slug, false);
        return await IssueAndRedirectAsync(link, cancellationToken);
    }

    [HttpPost]
    [EnableRateLimiting("auth"), Cairn.Server.Identity.BrowserCsrfExempt, RequestSizeLimit(4096)]
    public async Task<IActionResult> Unlock(string slug, [FromForm] string? code,
        CancellationToken cancellationToken)
    {
        var link = await ActiveLink(slug, cancellationToken);
        if (link is null) return NotFound();
        SetPrivateHeaders(link.SiteId);
        if (!SitePublicLinkAccess.VerifyCode(code, link.CodeHash))
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            return CodeForm(slug, true);
        }
        return await IssueAndRedirectAsync(link, cancellationToken);
    }

    [HttpGet("/_site-host/_public")]

    public async Task<IActionResult> RedeemSubdomain([FromQuery] string? ticket, [FromQuery] string? next,
        CancellationToken cancellationToken)
    {
        if (!hostPolicy.TryMatchSubdomain(Request, out var label) || !Guid.TryParseExact(label, "D", out var siteId))
            return NotFound();
        SetPrivateHeaders();
        var hash = SiteBrowserAccess.Hash(ticket);
        if (hash is null) return NotFound();

        var now = clock.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var ticketRow = await db.SitePublicTickets.AsNoTracking().SingleOrDefaultAsync(item =>
            item.TokenHash == hash && item.SiteId == siteId && item.ExpiresAt > now && item.ConsumedAt == null,
            cancellationToken);
        if (ticketRow is null) return NotFound();

        var link = await SitePublicLinkAccess.ActiveLinks(db, now)
            .Where(item => item.Id == ticketRow.LinkId && item.SiteId == siteId)
            .Join(db.Sites.AsNoTracking().Where(site => site.Id == siteId && site.IsPublic && site.PublicLinksOnly
                && site.CurrentReleaseId != null),
                l => l.SiteId, site => site.Id, (l, _) => l)
            .SingleOrDefaultAsync(cancellationToken);
        if (link is null) return NotFound();

        AuditRequestData.RecordSite(HttpContext, siteId);
        if (HttpContext.Features.Get<AuditRequestData>() is { } audit)
            audit.AccessLinkId = link.Id;

        var changed = await db.SitePublicTickets.Where(item => item.Id == ticketRow.Id && item.ConsumedAt == null
                && item.ExpiresAt > now)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.ConsumedAt, now), cancellationToken);
        if (changed != 1) return NotFound();

        var (sessionToken, expires) = await publicAccess.CreateSessionAsync(link, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        publicAccess.IssueSubdomainSessionCookie(Response, siteId, sessionToken, expires);
        Response.Headers.Location = SiteVisitController.SanitizeNextPath(next);
        return StatusCode(StatusCodes.Status303SeeOther);
    }

    private async Task<IActionResult> IssueAndRedirectAsync(SitePublicLink link, CancellationToken cancellationToken)
    {
        if (!hostPolicy.WildcardEnabled)
        {
            await publicAccess.IssueSessionAsync(Response, link, cancellationToken);
            return SeeSite(link.SiteId);
        }

        var ticket = await publicAccess.IssueTicketAsync(link, cancellationToken);
        Response.Headers.Location = new Uri(
            hostPolicy.BuildDefaultSiteUri(link.SiteId),
            $"_public?ticket={Uri.EscapeDataString(ticket)}").AbsoluteUri;
        return StatusCode(StatusCodes.Status303SeeOther);
    }

    private async Task<SitePublicLink?> ActiveLink(string slug, CancellationToken cancellationToken)
    {
        if ((hostPolicy.BaseUrl is not null && !hostPolicy.MatchesApex(Request)) || slug.Length is < 12 or > 32
            || !slug.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return null;
        var now = clock.GetUtcNow();
        var active = await SitePublicLinkAccess.ActiveLinks(db, now).Where(link => link.Slug == slug)
            .Join(db.Sites.AsNoTracking().Where(site => site.IsPublic && site.PublicLinksOnly
                && site.CurrentReleaseId != null),
                link => link.SiteId, site => site.Id, (link, _) => link)
            .SingleOrDefaultAsync(cancellationToken);
        if (active is not null && HttpContext.Features.Get<AuditRequestData>() is { } audit)
        {
            audit.AccessLinkId = active.Id;
            audit.ResourceType = "site";
            audit.ResourceId = active.SiteId;
            audit.SiteId = active.SiteId;
        }
        return active;
    }

    private IActionResult SeeSite(Guid siteId)
    {
        Response.Headers.Location = $"/s/{siteId:D}/";
        return StatusCode(StatusCodes.Status303SeeOther);
    }

    private ContentResult CodeForm(string slug, bool invalid)
    {
        var action = WebUtility.HtmlEncode($"/p/{slug}");
        var message = invalid ? "<p role=\"alert\">授权码无效，请重试。</p>" : string.Empty;
        return Content($$"""
            <!doctype html><html lang="zh-CN"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
            <title>站点访问</title><style>body{font:16px system-ui,sans-serif;max-width:420px;margin:12vh auto;padding:24px;color:#18332d}form{display:grid;gap:14px}input,button{font:inherit;padding:10px;border:1px solid #abc4be;border-radius:8px}button{background:#08766d;color:white;cursor:pointer}p{color:#b42332}</style>
            <h1>输入站点授权码</h1>{{message}}<form method="post" action="{{action}}"><label for="code">授权码</label><input id="code" name="code" type="password" autocomplete="off" required maxlength="64" autofocus><button type="submit">访问站点</button></form>
            </html>
            """, "text/html; charset=utf-8");
    }

    private void SetPrivateHeaders(Guid? redirectSiteId = null)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers.XContentTypeOptions = "nosniff";
        var formTargets = "'self'";
        if (redirectSiteId is { } siteId && hostPolicy.WildcardEnabled)
            formTargets += " " + hostPolicy.BuildDefaultSiteUri(siteId).GetLeftPart(UriPartial.Authority);
        Response.Headers.ContentSecurityPolicy = $"default-src 'none'; style-src 'unsafe-inline'; "
            + $"form-action {formTargets}; base-uri 'none'; frame-ancestors 'none'";
    }
}
