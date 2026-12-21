using System.Security.Claims;
using Cairn.Server.Audit;
using Cairn.Server.Data;
using Cairn.Server.Files;
using Cairn.Server.Identity;
using Cairn.Server.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Sites;

[ApiController]
public sealed class SitePreviewController(CairnDbContext db, SiteAccessService access,
    SiteBrowserAccess browserAccess, IImmutableBlobStore blobs, CanonicalUrlBuilder urls,
    CanonicalOriginResolver origins, TimeProvider clock) : ControllerBase
{
    [Authorize]
    [HttpPost("v1/sites/{siteId:guid}/releases/{releaseId:guid}/preview")]
    [HttpPost("v1/sites/{siteId:guid}/preview")]
    [Cairn.Server.Identity.BrowserAntiforgery]
    public async Task<IActionResult> Issue(Guid siteId, Guid? releaseId, CancellationToken cancellationToken)
    {
        var userId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var (site, role) = await access.ResolveAsync(siteId, userId, cancellationToken);
        var origin = origins.ForRequest(Request) ?? urls.Origin;
        if (site is null || role != WorkspaceRole.Owner || origin.Length == 0) return NotFound();
        var target = releaseId ?? site.CurrentReleaseId;
        if (target is not { } release || !await db.SiteReleases.AnyAsync(
                item => item.Id == release && item.SiteId == siteId, cancellationToken))
            return NotFound();
        var user = await db.Owners.AsNoTracking().SingleAsync(item => item.Id == userId, cancellationToken);
        var token = SiteBrowserAccess.NewToken();
        var expires = clock.GetUtcNow().AddMinutes(10);
        var path = PreviewPath(siteId, release);
        db.SiteBrowserSessions.Add(new SiteBrowserSession
        {
            SiteId = siteId, UserId = userId, TokenHash = SiteBrowserAccess.Hash(token, release)!,
            AuthVersion = user.AuthVersion,
            WebSessionAuthorized = !McpAuthConstants.HasDeviceAuthMethod(User),
            SecurityStamp = string.Empty,
            ExpiresAt = expires
        });
        await db.SaveChangesAsync(cancellationToken);
        var opaque = BrowserCookiePolicy.CanUseOpaqueSubresourceCookie(Request);
        Response.Cookies.Append(PreviewCookieName(siteId), token, new CookieOptions
        {
            HttpOnly = true,
            // Opaque-origin frames send cross-site subresource requests. Browsers also allow
            // Secure cookies on the verified loopback origin; non-loopback LAN HTTP falls back.
            Secure = opaque,
            SameSite = opaque ? SameSiteMode.None : SameSiteMode.Lax,
            Path = path,
            Expires = expires
        });
        Response.Headers.CacheControl = "no-store";
        return Ok(new { url = path, releaseId = release });
    }

    [HttpGet("v1/site-previews/{siteId:guid}/{releaseId:guid}")]
    [HttpGet("v1/site-previews/{siteId:guid}/{releaseId:guid}/{**path}")]
    [Cairn.Server.Hosting.PublicSurface]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> Get(Guid siteId, Guid releaseId, string? path,
        CancellationToken cancellationToken)
    {
        Request.Cookies.TryGetValue(PreviewCookieName(siteId), out var token);
        var userId = await browserAccess.ResolveTokenUserAsync(token, siteId, cancellationToken, HttpContext, previewReleaseId: releaseId);
        if (userId is null) return NotFound();
        AuditRequestData.RecordActor(HttpContext, userId.Value, "site");
        var (site, role) = await access.ResolveAsync(siteId, userId, cancellationToken);
        var origin = origins.ForRequest(Request) ?? urls.Origin;
        if (site is null || role != WorkspaceRole.Owner || origin.Length == 0) return NotFound();
        AuditRequestData.RecordSite(HttpContext, siteId);
        var directoryCandidate = !string.IsNullOrEmpty(path) && !path.EndsWith('/');
        if (string.IsNullOrEmpty(path) || path.EndsWith('/')) path = (path ?? string.Empty) + "index.html";
        if (path.Length > 500 || FilePath.Parse(path) is null) return NotFound();
        var normalizedPath = path.Normalize(System.Text.NormalizationForm.FormC).ToUpperInvariant();
        var assets = db.SiteAssets.AsNoTracking().Where(item => item.SiteReleaseId == releaseId
            && db.SiteReleases.Any(itemRelease => itemRelease.Id == releaseId && itemRelease.SiteId == siteId));
        var asset = await assets.SingleOrDefaultAsync(item => item.NormalizedPath == normalizedPath, cancellationToken);
        if (asset is null)
        {
            if (!directoryCandidate || !await assets.AnyAsync(
                    item => item.NormalizedPath == normalizedPath + "/INDEX.HTML", cancellationToken)) return NotFound();
            return LocalRedirect(Request.PathBase.Add(Request.Path).ToUriComponent() + "/" + Request.QueryString.ToUriComponent());
        }
        Stream stream;
        try { stream = blobs.OpenRead(asset.BlobKey); }
        catch (FileNotFoundException) { return Problem(statusCode: 503, title: "Preview asset is unavailable."); }
        Response.Headers.CacheControl = "no-store";
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        if (asset.ContentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
        {
            var root = origin + PreviewPath(siteId, releaseId);
            Response.Headers.ContentSecurityPolicy = SiteCspPolicy.BuildLegacyApexHeader(root, origin);
        }
        return File(stream, asset.ContentType);
    }

    internal static string PreviewCookieName(Guid siteId) => $"cairn_site_preview_{siteId:N}";
    private static string PreviewPath(Guid siteId, Guid releaseId) => $"/v1/site-previews/{siteId:D}/{releaseId:D}/";
}
