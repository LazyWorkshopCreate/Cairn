using System.Security.Cryptography;
using System.Text;
using Cairn.Server.Audit;
using Cairn.Server.Data;
using Cairn.Server.Files;
using Cairn.Server.Identity;
using Cairn.Server.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Sites;

[ApiController, Cairn.Server.Hosting.PublicSurface]

[Route("s/{siteId:guid}")]

public sealed class SiteGatewayController(CairnDbContext db, SiteAccessService access,
    SiteHostPolicy hostPolicy, SiteBrowserAccess browserAccess, SitePublicLinkAccess publicAccess,
    IImmutableBlobStore blobs, TimeProvider clock, CanonicalUrlBuilder urls,
    CanonicalOriginResolver origins) : ControllerBase
{
    [HttpGet]
    [HttpGet("{**path}")]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> Get(Guid siteId, string? path, CancellationToken cancellationToken)
    {
        if (hostPolicy.BaseUrl is not null && !hostPolicy.MatchesApex(Request)) return NotFound();
        var userId = await browserAccess.ResolveUserAsync(Request, siteId, cancellationToken);
        if (userId is { } actor) AuditRequestData.RecordActor(HttpContext, actor, "site");
        var (site, role) = await access.ResolveAsync(siteId, userId, cancellationToken, includePublic: true);
        Guid? activeLinkId = null;
        if (role < WorkspaceRole.ReadOnly)
        {
            activeLinkId = await publicAccess.ResolveActiveLinkAsync(Request, siteId, cancellationToken);
            if (activeLinkId is null) return NotFound();
            site = await FindLinkOnlySiteAsync(siteId, cancellationToken);
            if (HttpContext.Features.Get<AuditRequestData>() is { } audit) audit.AccessLinkId = activeLinkId;
        }
        if (site?.CurrentReleaseId is null) return NotFound();
        AuditRequestData.RecordSite(HttpContext, siteId);

        if (hostPolicy.WildcardEnabled)
        {
            return await RedirectToSubdomainAsync(site, path, userId, activeLinkId, cancellationToken);
        }

        return await ServeAssetAsync(site, path, isSubdomain: false, cancellationToken);
    }

    [HttpGet("/_site-host")]
    [HttpGet("/_site-host/{**path}")]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> GetSubdomain(string? path, CancellationToken cancellationToken)
    {
        if (!hostPolicy.TryMatchSubdomain(Request, out var label)) return NotFound();

        Site? site;
        if (Guid.TryParseExact(label, "D", out var siteId))
        {
            var userId = await browserAccess.ResolveUserAsync(Request, siteId, cancellationToken);
            if (userId is { } actor) AuditRequestData.RecordActor(HttpContext, actor, "site");
            WorkspaceRole role;
            (site, role) = await access.ResolveAsync(siteId, userId, cancellationToken, includePublic: true);
            if (role < WorkspaceRole.ReadOnly)
            {
                var linkId = await publicAccess.ResolveActiveLinkAsync(Request, siteId, cancellationToken);
                if (linkId is null) return NotFound();
                site = await FindLinkOnlySiteAsync(siteId, cancellationToken);
                if (HttpContext.Features.Get<AuditRequestData>() is { } audit) audit.AccessLinkId = linkId;
            }
            if (site?.CurrentReleaseId is null) return NotFound();
        }
        else if (SiteSubdomainValidator.NormalizeAndValidate(label, out var customSubdomain, out _))
        {
            site = await db.Sites.AsNoTracking().SingleOrDefaultAsync(
                item => item.CustomSubdomain == customSubdomain, cancellationToken);
            if (site?.CurrentReleaseId is null
                || !site.IsPublic
                || site.PublicLinksOnly)
                return NotFound();
        }
        else
        {
            return NotFound();
        }

        AuditRequestData.RecordSite(HttpContext, site.Id);
        return await ServeAssetAsync(site, path, isSubdomain: true, cancellationToken);
    }

    private Task<Site?> FindLinkOnlySiteAsync(Guid siteId, CancellationToken ct) =>
        db.Sites.AsNoTracking().SingleOrDefaultAsync(site => site.Id == siteId
            && site.IsPublic && site.PublicLinksOnly, ct);

    private async Task<IActionResult> RedirectToSubdomainAsync(Site site, string? path,
        Guid? userId, Guid? activeLinkId, CancellationToken cancellationToken)
    {
        var relativePath = path ?? string.Empty;
        var candidate = string.IsNullOrEmpty(relativePath) || relativePath.EndsWith('/')
            ? relativePath + "index.html"
            : relativePath;
        if (candidate.Length > 500 || FilePath.Parse(candidate) is null) return NotFound();

        Response.Headers.CacheControl = "no-store";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        var query = Request.QueryString.Value ?? string.Empty;

        if (site.IsPublic && !site.PublicLinksOnly)
        {
            var target = new Uri(hostPolicy.BuildCanonicalSiteUri(site), relativePath + query);
            return Redirect(target.AbsoluteUri);
        }

        var next = "/" + relativePath + query;
        if (userId is { } actorId)
        {
            var user = await db.Owners.AsNoTracking().SingleOrDefaultAsync(item => item.Id == actorId, cancellationToken);
            if (user is null)
                return NotFound();

            var rawToken = SiteBrowserAccess.NewToken();
            var webAuthorized = HttpContext.Features.Get<SiteSessionProvenance>()?.WebSessionAuthorized == true;
            db.SiteAccessTickets.Add(new SiteAccessTicket
            {
                SiteId = site.Id,
                UserId = actorId,
                TokenHash = SiteBrowserAccess.Hash(rawToken)!,
                AuthVersion = user.AuthVersion,
                WebSessionAuthorized = webAuthorized,
                SecurityStamp = string.Empty,
                ExpiresAt = clock.GetUtcNow().AddMinutes(2)
            });
            await db.SaveChangesAsync(cancellationToken);
            var target = new Uri(hostPolicy.BuildDefaultSiteUri(site.Id),
                $"_auth?ticket={Uri.EscapeDataString(rawToken)}&next={Uri.EscapeDataString(next)}");
            return Redirect(target.AbsoluteUri);
        }

        if (activeLinkId is { } linkId)
        {
            var link = await SitePublicLinkAccess.ActiveLinks(db, clock.GetUtcNow()).SingleOrDefaultAsync(
                item => item.Id == linkId && item.SiteId == site.Id,
                cancellationToken);
            if (link is null) return NotFound();
            var rawTicket = await publicAccess.IssueTicketAsync(link, cancellationToken);
            var target = new Uri(hostPolicy.BuildDefaultSiteUri(site.Id),
                $"_public?ticket={Uri.EscapeDataString(rawTicket)}&next={Uri.EscapeDataString(next)}");
            return Redirect(target.AbsoluteUri);
        }

        return NotFound();
    }

    private async Task<IActionResult> ServeAssetAsync(Site site, string? path, bool isSubdomain,
        CancellationToken cancellationToken)
    {
        var directoryCandidate = !string.IsNullOrEmpty(path) && !path.EndsWith('/');
        if (string.IsNullOrEmpty(path) || path.EndsWith('/')) path = (path ?? string.Empty) + "index.html";
        if (path.Length > 500 || FilePath.Parse(path) is null) return NotFound();
        var normalizedPath = path.Normalize(System.Text.NormalizationForm.FormC).ToUpperInvariant();
        var asset = await db.SiteAssets.AsNoTracking().SingleOrDefaultAsync(item =>
            item.SiteReleaseId == site.CurrentReleaseId && item.NormalizedPath == normalizedPath,
            cancellationToken);
        if (asset is null)
        {
            if (!directoryCandidate || !await db.SiteAssets.AnyAsync(item =>
                item.SiteReleaseId == site.CurrentReleaseId && item.NormalizedPath == normalizedPath + "/INDEX.HTML",
                cancellationToken)) return NotFound();

            var requestPath = Request.Path;
            if (isSubdomain) requestPath.StartsWithSegments("/_site-host", out requestPath);
            Response.Headers.CacheControl = "no-store";
            return LocalRedirect(Request.PathBase.Add(requestPath).ToUriComponent() + "/" + Request.QueryString.ToUriComponent());
        }
        Stream stream;
        try { stream = blobs.OpenRead(asset.BlobKey); }
        catch (FileNotFoundException) { return Problem(statusCode: 503, title: "Published asset is unavailable."); }
        Response.Headers.CacheControl = "no-store";
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        if (isSubdomain)
            Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";

        if (asset.ContentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
        {
            var logicalPage = SHA256.HashData(Encoding.UTF8.GetBytes($"{site.Id:D}/{normalizedPath}"));
            AuditRequestData.RecordResource(HttpContext, "site-page", new Guid(logicalPage.AsSpan(0, 16)));
            if (isSubdomain)
            {
                Response.Headers["Cross-Origin-Opener-Policy"] = "same-origin";
                Response.Headers["Permissions-Policy"] = "microphone=(self), camera=(self), geolocation=(), payment=(), usb=()";
                Response.Headers.ContentSecurityPolicy = ReadSubdomainCsp(site);
            }
            else
            {
                var origin = origins.ForRequest(Request) ?? urls.Origin;
                var siteRoot = hostPolicy.BaseUrl is null ? origin + hostPolicy.SitePath(site, canonical: false)
                    : hostPolicy.SitePath(site, canonical: false);
                Response.Headers.ContentSecurityPolicy = SiteCspPolicy.BuildLegacyApexHeader(siteRoot);
            }
        }
        return File(stream, asset.ContentType);
    }

    private string ReadSubdomainCsp(Site site) => SiteCspPolicy.BuildSubdomainHeader(site,
        SiteHostPolicy.GetForbiddenExternalCspHosts(HttpContext.RequestServices.GetRequiredService<IConfiguration>()));

}
