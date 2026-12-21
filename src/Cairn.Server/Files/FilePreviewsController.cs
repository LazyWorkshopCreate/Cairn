using System.Security.Claims;
using System.Text;
using Cairn.Server.Audit;
using Cairn.Server.Data;
using Cairn.Server.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Files;

[ApiController]
[Route("v1/workspaces/{workspaceId:guid}/previews")]
public sealed class FilePreviewsController(CairnDbContext db, WorkspaceAccessService access,
    FileTreeService tree, IImmutableBlobStore blobs) : ControllerBase
{

    [HttpGet("{**path}"), Cairn.Server.Hosting.RequiresWriteLease]

    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> Get(Guid workspaceId, string? path,
        [FromQuery] string theme = "light", [FromQuery] int columns = 1,
        [FromQuery] bool wide = false, [FromQuery] Guid? revisionId = null,
        CancellationToken cancellationToken = default)
    {
        if (theme is not ("light" or "dark" or "system") || columns is < 1 or > 3)
            return BadRequest();
        var userId = Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : (Guid?)null;
        var (_, role) = await access.ResolveAsync(workspaceId, userId, cancellationToken);
        if (role < WorkspaceRole.ReadOnly) return NotFound();
        if (revisionId is not null && userId is null) return NotFound();
        var segments = FilePath.Parse(path);
        if (segments is null) return UnprocessableEntity();
        var node = await tree.ResolveAsync(workspaceId, segments, cancellationToken);
        if (node is null || node.Kind is not (FileNodeKind.Markdown or FileNodeKind.Html)
            || node.CurrentRevisionId is null) return NotFound();
        return await RenderPreviewForNodeAsync(
            workspaceId, node, segments, theme, columns, wide, revisionId, cancellationToken);
    }

    [Authorize]
    [HttpGet("/v1/workspaces/{workspaceId:guid}/files/nodes/{nodeId:guid}/preview-media")]

    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> Media(Guid workspaceId, Guid nodeId, [FromQuery] Guid? revisionId, CancellationToken ct)
    {
        var userId = Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : (Guid?)null;
        var (_, role) = await access.ResolveAsync(workspaceId, userId, ct);
        if (role < WorkspaceRole.ReadOnly) return NotFound();
        var node = await db.FileNodes.AsNoTracking().SingleOrDefaultAsync(item => item.Id == nodeId
            && item.WorkspaceId == workspaceId && item.DeletedAt == null, ct);
        if (node is null || !IsOnlineMedia(node) || !await tree.IsActiveNodeAsync(workspaceId, nodeId, ct))
            return NotFound();
        var targetId = revisionId ?? node.CurrentRevisionId;
        var revision = await db.FileRevisions.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == targetId && item.FileNodeId == nodeId, ct);
        if (revision is null) return NotFound();
        Stream stream;
        try { stream = blobs.OpenRead(revision.BlobKey); }
        catch (FileNotFoundException) { return Problem(statusCode: 503, title: "Stored media is unavailable."); }
        Response.Headers.CacheControl = "no-store";
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers.ContentSecurityPolicy = PreviewResponsePolicy.Media;
        AuditRequestData.RecordResource(HttpContext, "document", nodeId, workspaceId);
        return File(stream, revision.ContentType, enableRangeProcessing: true);
    }

    private static bool IsOnlineMedia(FileNode node) => node.Kind == FileNodeKind.Image
        || node.Kind == FileNodeKind.Asset && Path.GetExtension(node.Name).ToLowerInvariant() is ".mp4" or ".mp3" or ".m4a";

    [Authorize]
    [HttpGet("/v1/workspaces/{workspaceId:guid}/files/nodes/{nodeId:guid}/preview")]

    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> GetByNodeId(Guid workspaceId, Guid nodeId,
        [FromQuery] string theme = "light", [FromQuery] int columns = 1,
        [FromQuery] bool wide = false, [FromQuery] Guid? revisionId = null,
        CancellationToken cancellationToken = default)
    {
        if (theme is not ("light" or "dark" or "system") || columns is < 1 or > 3)
            return BadRequest();
        var userId = Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : (Guid?)null;
        if (userId is null) return Unauthorized();
        var (_, role) = await access.ResolveAsync(workspaceId, userId, cancellationToken);
        if (role < WorkspaceRole.ReadOnly) return NotFound();
        var node = await db.FileNodes.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == nodeId
                && item.WorkspaceId == workspaceId
                && item.DeletedAt == null, cancellationToken);
        if (node is null || node.Kind is not (FileNodeKind.Markdown or FileNodeKind.Html)
            || node.CurrentRevisionId is null
            || !await tree.IsActiveNodeAsync(workspaceId, node.Id, cancellationToken))
            return NotFound();
        var segments = await ShareAssetScope.ResolveActivePathAsync(db, workspaceId, node, cancellationToken);
        if (segments is null) return NotFound();
        return await RenderPreviewForNodeAsync(
            workspaceId, node, segments, theme, columns, wide, revisionId, cancellationToken);
    }

    private async Task<IActionResult> RenderPreviewForNodeAsync(
        Guid workspaceId,
        FileNode node,
        IReadOnlyList<string> segments,
        string theme,
        int columns,
        bool wide,
        Guid? revisionId,
        CancellationToken cancellationToken)
    {
        var targetRevisionId = revisionId ?? node.CurrentRevisionId!.Value;
        var revision = await db.FileRevisions.AsNoTracking().SingleOrDefaultAsync(item =>
            item.Id == targetRevisionId && item.FileNodeId == node.Id, cancellationToken);
        if (revision is null) return NotFound();

        byte[] bytes;
        try { bytes = await blobs.ReadAsync(revision.BlobKey, cancellationToken); }
        catch (FileNotFoundException) { return Problem(statusCode: 503, title: "Stored file is unavailable."); }
        var protectedMedia = new Dictionary<string, string>(StringComparer.Ordinal);
        var html = await PreviewHtmlBuilder.RenderAsync(Encoding.UTF8.GetString(bytes), node.Kind,
            segments, workspaceId, async assetPath =>
            {
                var asset = await tree.ResolveAsync(workspaceId, assetPath, cancellationToken);
                if (asset is not { Kind: FileNodeKind.Image or FileNodeKind.Asset, CurrentRevisionId: not null }
                    || asset.DeletedAt is not null) return false;
                if (IsOnlineMedia(asset))
                {
                    protectedMedia[string.Join('/', assetPath)] = $"/v1/workspaces/{workspaceId:D}/files/nodes/{asset.Id:D}/preview-media";
                    return true;
                }
                return asset.Kind == FileNodeKind.Asset && FileContentValidator.IsAssetName(asset.Name);
            }, theme, columns, wide, protectedMediaUrl: path => protectedMedia.GetValueOrDefault(string.Join('/', path)));
        // HTTP CSP 的 sandbox 与外层 iframe 的 sandbox 叠加取交集：两侧必须授予同一组能力，
        // 只给 iframe 加 allow-popups 不生效（codex review R2）。
        //   allow-popups-to-escape-sandbox：新标签打开 /viewer 时不继承禁脚本沙箱；
        //   allow-downloads：资源卡片的 download 链接在沙箱内可触发用户发起的下载。
        // 仍未授予 allow-scripts；文档内容不能执行脚本，也不能自行发起下载或网络请求。
        Response.Headers.ContentSecurityPolicy =
            "sandbox allow-same-origin allow-popups allow-popups-to-escape-sandbox allow-downloads; default-src 'none'; " +
            "script-src 'none'; img-src 'self'; media-src 'self'; style-src 'self' 'unsafe-inline'; font-src 'self'; " +
            "connect-src 'none'; form-action 'none'; base-uri 'none'; object-src 'none'";
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers.CacheControl = "no-store";
        AuditRequestData.RecordResource(HttpContext, "document", node.Id, workspaceId);
        return Content(html, "text/html; charset=utf-8");
    }
}
