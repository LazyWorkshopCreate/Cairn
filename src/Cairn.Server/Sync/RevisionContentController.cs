using System.Security.Claims;
using Cairn.Server.Audit;
using Cairn.Server.Data;
using Cairn.Server.Files;
using Cairn.Server.Identity;
using Cairn.Server.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Sync;

[ApiController]

[Route("v1/workspaces/{workspaceId:guid}/revisions")]
public sealed class RevisionContentController(
    CairnDbContext db,
    WorkspaceAccessService access,
    FileTreeService tree,
    IImmutableBlobStore blobs) : ControllerBase
{
    [HttpGet("{revisionId:guid}/content")]
    [HttpHead("{revisionId:guid}/content")]

    [DesktopSyncTelemetry(acceptsResume: true)]
    public async Task<IActionResult> Content(Guid workspaceId, Guid revisionId,
        [FromQuery] string? download = null, CancellationToken cancellationToken = default)
    {
        var forceDownloadParam = download switch
        {
            null or "" or "0" => false,
            "1" => true,
            _ when bool.TryParse(download, out var parsed) => parsed,
            _ => (bool?)null
        };
        if (forceDownloadParam is null) return BadRequest(new { error = "invalid_download_flag" });

        var userId = Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : (Guid?)null;
        var (_, role) = await access.ResolveAsync(workspaceId, userId, cancellationToken);
        if (role < WorkspaceRole.ReadOnly) return NotFound();
        // 只按 revisionId 返回字节是不够的：必须校验 revision 所属节点属于该工作空间
        // 且节点及祖先文件夹均未删除；匿名访客（含公开空间）绝不允许跨越 CurrentRevisionId 读取历史修订。
        var row = await (from revision in db.FileRevisions.AsNoTracking()
                         join node in db.FileNodes.AsNoTracking() on revision.FileNodeId equals node.Id
                         where revision.Id == revisionId && node.WorkspaceId == workspaceId
                             && node.DeletedAt == null
                         select new
                         {
                             revision.Id,
                             revision.FileNodeId,
                             revision.BlobKey,
                             revision.ContentType,
                             Node = node
                         })
            .SingleOrDefaultAsync(cancellationToken);
        if (row is null || !await tree.IsActiveNodeAsync(workspaceId, row.FileNodeId, cancellationToken))
            return NotFound();
        if (userId is null && row.Id != row.Node.CurrentRevisionId)
            return NotFound();
        AuditRequestData.RecordResource(HttpContext, "document", row.FileNodeId, workspaceId);
        var etag = $"\"{revisionId:N}\"";
        var isAttachment = row.Node.Kind == FileNodeKind.Asset
            && FileContentValidator.IsAttachmentName(row.Node.Name);
        var viewerDocument = row.Node.Kind == FileNodeKind.Asset
            && Path.GetExtension(row.Node.Name).ToLowerInvariant() == ".pdf";
        var forceDownload = isAttachment || viewerDocument || forceDownloadParam.Value;
        Response.Headers.ETag = etag;
        // 每次访问都要回源做 ACL 校验：权限/租约撤销后，一年期 immutable 缓存
        // 会让浏览器继续读到已无权访问的正文。ETag + 304 仍可省去正文传输，
        // 本地 Blob 仓负责真正的长期缓存（§8.5）。
        Response.Headers.CacheControl = "private, no-cache, max-age=0, must-revalidate";
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers.AcceptRanges = "bytes";
        if (forceDownload)
            Response.Headers.ContentSecurityPolicy = PreviewResponsePolicy.Download;
        else if (row.Node.Kind is FileNodeKind.Image or FileNodeKind.Asset)
            Response.Headers.ContentSecurityPolicy = PreviewResponsePolicy.Media;
        if (SyncPayload.NotModified(Request, etag)) return StatusCode(StatusCodes.Status304NotModified);
        Stream stream;
        try { stream = blobs.OpenRead(row.BlobKey); }
        catch (FileNotFoundException)
        {
            return Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Stored revision is unavailable.");
        }
        var contentType = row.Node.Kind is FileNodeKind.Markdown or FileNodeKind.Html
            ? "text/plain; charset=utf-8"
            : isAttachment ? "application/octet-stream" : row.ContentType;
        if (forceDownload)
            return File(stream, contentType, fileDownloadName: row.Node.Name, enableRangeProcessing: true);
        return File(stream, contentType, enableRangeProcessing: true);
    }
}
