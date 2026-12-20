using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Cairn.Server.Audit;
using Cairn.Server.Data;
using Cairn.Server.Files;
using Cairn.Server.Sites;
using Cairn.Server.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Sync;

internal sealed record SiteManifestAsset(string Path, string ContentType, string Sha256, long Length);

internal sealed record SiteReleaseManifest(Guid SiteId, Guid ReleaseId,
    IReadOnlyList<SiteManifestAsset> Assets, WorkspaceRole? Role = null);

[ApiController]

[Route("v1/sites/{siteId:guid}/releases/{releaseId:guid}")]
public sealed class SiteSyncController(
    CairnDbContext db, SiteAccessService access, IImmutableBlobStore blobs,
    IConfiguration configuration, SiteHostPolicy hostPolicy) : ControllerBase
{
    [HttpGet("manifest")]

    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> Manifest(Guid siteId, Guid releaseId,
        CancellationToken cancellationToken)
    {
        var role = await ResolveReadableRoleAsync(siteId, releaseId, cancellationToken);
        if (role is null) return NotFound();
        var assets = await db.SiteAssets.AsNoTracking()
            .Where(item => item.SiteReleaseId == releaseId)
            .OrderBy(item => item.NormalizedPath).ToListAsync(cancellationToken);
        var payload = new SiteReleaseManifest(siteId, releaseId,
            assets.Select(item => new SiteManifestAsset(item.Path, item.ContentType,
                item.Sha256, item.Length)).ToArray(),
            role.Value);
        var (json, etag) = SyncPayload.Serialize(payload);
        Response.Headers.ETag = etag;
        Response.Headers.CacheControl = "private, no-cache";
        if (SyncPayload.NotModified(Request, etag)) return StatusCode(StatusCodes.Status304NotModified);
        AuditRequestData.RecordResultCount(HttpContext, assets.Count);
        return Content(json, "application/json; charset=utf-8");
    }

    [HttpGet("assets/{**path}")]

    public async Task<IActionResult> Asset(Guid siteId, Guid releaseId, string? path,
        CancellationToken cancellationToken)
    {
        if (await ResolveReadableRoleAsync(siteId, releaseId, cancellationToken) is null) return NotFound();
        if (string.IsNullOrEmpty(path) || path.Length > 500 || FilePath.Parse(path) is null) return NotFound();
        var normalizedPath = path.Normalize(System.Text.NormalizationForm.FormC).ToUpperInvariant();
        var asset = await db.SiteAssets.AsNoTracking().SingleOrDefaultAsync(
            item => item.SiteReleaseId == releaseId && item.NormalizedPath == normalizedPath,
            cancellationToken);
        if (asset is null) return NotFound();
        Stream stream;
        try { stream = blobs.OpenRead(asset.BlobKey); }
        catch (FileNotFoundException)
        {
            return Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Published asset is unavailable.");
        }
        Response.Headers.CacheControl = "no-store";
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        if (asset.ContentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
        {
            Response.Headers.ContentSecurityPolicy = ContentSecurityPolicy(siteId);
            var logicalPage = SHA256.HashData(Encoding.UTF8.GetBytes($"{siteId:D}/{normalizedPath}"));
            AuditRequestData.RecordResource(HttpContext, "site-page", new Guid(logicalPage.AsSpan(0, 16)));
        }
        return File(stream, asset.ContentType, enableRangeProcessing: true);
    }

    private Guid? CurrentUserId => Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    private async Task<WorkspaceRole?> ResolveReadableRoleAsync(Guid siteId, Guid releaseId, CancellationToken cancellationToken)
    {
        var (site, role) = await access.ResolveAsync(siteId, CurrentUserId, cancellationToken);
        if (site is null || role < WorkspaceRole.ReadOnly) return null;
        if (role < WorkspaceRole.Admin && site.CurrentReleaseId != releaseId) return null;
        return await db.SiteReleases.AsNoTracking().AnyAsync(
            item => item.Id == releaseId && item.SiteId == siteId, cancellationToken)
            ? role
            : null;
    }

    // 与 SiteGatewayController 保持同样的沙箱边界：脚本只能来自站点域，
    // 连接、worker、frame、object、font、form 全部禁用，且不允许被嵌入。
    private string ContentSecurityPolicy(Guid siteId)
    {
        var configured = configuration["Sites:BaseUrl"];
        var siteRoot = Uri.TryCreate(configured ?? hostPolicy.BaseUrl?.ToString(),
            UriKind.Absolute, out var uri)
            ? $"{uri.GetLeftPart(UriPartial.Authority)}/s/{siteId:D}/" : string.Empty;
        var source = string.IsNullOrEmpty(siteRoot) ? "'none'" : $"'unsafe-inline' {siteRoot}";
        var media = string.IsNullOrEmpty(siteRoot) ? "'none'" : $"{siteRoot} data: blob:";
        return "sandbox allow-scripts allow-popups allow-popups-to-escape-sandbox; default-src 'none'; " +
            $"script-src {source}; style-src {source}; img-src {media}; media-src {media}; " +
            "connect-src 'none'; worker-src 'none'; frame-src 'none'; " +
            "object-src 'none'; font-src 'none'; form-action 'none'; base-uri 'none'; frame-ancestors 'none'";
    }
}
