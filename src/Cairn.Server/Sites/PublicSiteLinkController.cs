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

    private const string SiteBrand = """
        <span class="site-brand"><svg xmlns="http://www.w3.org/2000/svg" width="82" height="24" role="img" aria-label="Cairn" viewBox="0 0 328 96"><path fill="#D8760A" d="M32 19 47 6Q50 3.4 54 4L70 6.5Q73 7 75 9L83 17Q87.5 22 81 24L61 29Q58.5 29.6 55 29L34 26Q26 25 32 19Z"/><path fill="#0B6B5F" d="M7 52 9 46Q10 43 12 41.5L23 33Q25.5 31 29 31.5L54 35Q61 36 58 42L54.5 48Q53 50.5 50 51.25L14 60.25Q4 62.75 7 52Z"/><path fill="#0B6B5F" d="M4 77 11 69Q13 66.5 16 65.75L49 57.5Q54 56.25 58 57.5L79 64.5Q82 65.5 84 68.5L92 80Q98 89 86 89.6L45 92Q41 92.2 38 92L10 90Q-6 89 4 77Z"/><g fill="#102E2A" fill-rule="evenodd"><path transform="translate(2 0)" d="M165 34 155 38C152 30.5 147 26.5 138 26.5 126 26.5 119 35.5 119 48S126 69.5 138 69.5C146.5 69.5 152.5 65.5 155.5 57.5L165.5 61C161.5 73.5 151.5 80 138 80 119.5 80 107.5 66 107.5 48S120 16 138 16C151 16 161 22.5 165 34Z"/><path transform="translate(6 0)" d="M170 47C172 37.5 180.5 32.5 191.5 32.5 204.5 32.5 212 39 212 51V79H201.5V73.5C198 78 193 80 186.5 80 176.5 80 169.5 74.5 169.5 66 169.5 56 177.5 52.5 188 51.5L201 50V49.5C201 44 197.5 41.5 191.5 41.5 186 41.5 182.5 44 181 49ZM201 58 190 59.5Q180.5 60.5 180.5 65.5C180.5 69.5 183.5 71.5 188.5 71.5 196 71.5 201 67 201 60.5Z"/><path transform="translate(6 0)" d="M221 21.5 224.5 17Q225.8 15.5 228 15.5L230.5 16Q232.3 16.4 232.9 18L234 21.5Q235 25 231.5 25.8L224.5 27Q217 28 221 21.5Z M221.5 33.5H232.5V79H221.5Z"/><path transform="translate(6 0)" d="M242.5 33.5H253V41C256 35 261 32.5 267.5 32.5H270V43.5H266.5C258.5 43.5 253.5 48 253.5 57V79H242.5Z"/><path transform="translate(8 0)" d="M276 33.5H286.5V39.5C289.5 35 294.5 32.5 301 32.5 312 32.5 318 39.5 318 51V79H307V53C307 45.5 304 42.5 298 42.5 291.5 42.5 287 47 287 54.5V79H276Z"/></g></svg></span>
        """;

    private ContentResult CodeForm(string slug, bool invalid)
    {
        var action = WebUtility.HtmlEncode($"/p/{slug}");
        var message = invalid ? "<p role=\"alert\">授权码无效，请重试。</p>" : string.Empty;
        return Content($$"""
            <!doctype html><html lang="zh-CN"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
            <title>站点访问</title><style>
            body{margin:0;background:#fff;color:#16181d;font:14px/1.5 Inter,"Noto Sans SC","Microsoft YaHei",system-ui,sans-serif}
            .site-brand{display:inline-flex;align-items:center;line-height:0}
            .site-gate{max-width:432px;margin:clamp(16px,12vh,96px) auto;padding:24px}
            .site-gate :focus-visible{outline:2px solid #0b6b5f;outline-offset:2px}
            h1{font-size:26px;margin:32px 0 12px}
            form{display:grid;gap:10px;margin-top:24px}
            input,button{min-width:0;min-height:44px;box-sizing:border-box;font:inherit;font-size:16px;padding:8px 12px;border:1px solid #758781;border-radius:6px}
            button{background:#0b6b5f;border-color:#0b6b5f;color:#fff;cursor:pointer;font-weight:600;min-height:48px;margin-top:8px}
            button:hover{background:#07554b}
            [role=alert]{padding:8px 12px;border-radius:6px;color:#8c2424;background:#fbeceb}
            </style>
            <main class="site-gate">{{SiteBrand}}<h1>输入站点授权码</h1><p>请使用站点所有者提供的授权码查看内容。</p>
            {{message}}<form method="post" action="{{action}}"><label for="code">授权码</label><input id="code" name="code" type="password" autocomplete="off" required maxlength="64" autofocus><button type="submit">访问站点</button></form></main>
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
