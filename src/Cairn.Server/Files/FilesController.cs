using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Cairn.Server.Audit;
using Cairn.Server.Data;
using Cairn.Server.Workspaces;
using Cairn.Server.Sync;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Files;

[ApiController]
[Route("v1/workspaces/{workspaceId:guid}/files")]
public sealed class FilesController(
    CairnDbContext db,
    WorkspaceAccessService access,
    FileTreeService tree,
    IImmutableBlobStore blobs,
    FileRevisionWriter revisionWriter,
    UploadStagingBudget staging,
    IConfiguration configuration) : ControllerBase
{
    private Guid? CurrentUserId => Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    private static bool CannotBeParent(FileNode node) =>
        node.Kind is FileNodeKind.Image or FileNodeKind.Asset || node.DeletedAt is not null;

    [HttpGet("tree"), Cairn.Server.Hosting.RequiresWriteLease]

    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> Children(Guid workspaceId, [FromQuery] Guid? parentId, CancellationToken cancellationToken)
    {
        var (_, role) = await access.ResolveAsync(workspaceId, CurrentUserId, cancellationToken);
        if (role < WorkspaceRole.ReadOnly) return NotFound();
        var parent = parentId is null
            ? await tree.EnsureRootAsync(workspaceId, cancellationToken)
            : await db.FileNodes.AsNoTracking().SingleOrDefaultAsync(item => item.Id == parentId
                && item.WorkspaceId == workspaceId
                && item.Kind != FileNodeKind.Image && item.Kind != FileNodeKind.Asset
                && item.DeletedAt == null, cancellationToken);
        if (parent is null || (parentId is not null && !await tree.IsActiveNodeAsync(workspaceId, parent.Id, cancellationToken)))
            return NotFound();
        var visible = db.FileNodes.AsNoTracking().Where(item => item.WorkspaceId == workspaceId && item.DeletedAt == null);
        var rows = await visible.Where(item => item.ParentId == parent.Id)
            .OrderBy(item => item.SortOrder).ThenBy(item => item.Name)
            .Select(item => new { Node = item, HasChildren = visible.Any(child => child.ParentId == item.Id) })
            .ToListAsync(cancellationToken);
        var nodes = rows.Select(row => new
        {
            row.Node.Id, row.Node.Name, row.Node.Kind, row.Node.Description, row.Node.Tags, row.Node.TreeVersion,
            row.Node.CurrentRevisionId, row.HasChildren
        }).ToList();
        AuditRequestData.RecordResource(HttpContext, "folder", parent.Id, workspaceId);
        AuditRequestData.RecordResultCount(HttpContext, nodes.Count);
        return Ok(new { parentId = parent.Id, nodes });
    }

    [HttpGet("{**path}"), Cairn.Server.Hosting.RequiresWriteLease]
    [HttpHead("{**path}")]

    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> GetFile(Guid workspaceId, string? path, CancellationToken cancellationToken)
    {
        var (_, role) = await access.ResolveAsync(workspaceId, CurrentUserId, cancellationToken);
        if (role < WorkspaceRole.ReadOnly) return NotFound();
        var segments = FilePath.Parse(path);
        if (segments is null) return UnprocessableEntity();
        var node = await tree.ResolveAsync(workspaceId, segments, cancellationToken);
        if (node is null) return NotFound();
        return await ServeFileNodeAsync(workspaceId, node, cancellationToken);
    }

    // Symmetric read by node identity: clients that only hold a deep-link node ID can fetch raw
    // content, with the same ACL, classification, X-Cairn-Node-Id, Range and Sandbox CSP path
    // as the path-based GetFile (SOL-R2-04).

    [HttpGet("nodes/{nodeId:guid}/content")]
    [HttpHead("nodes/{nodeId:guid}/content")]

    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> GetNodeContent(Guid workspaceId, Guid nodeId, CancellationToken cancellationToken)
    {
        var (_, role) = await access.ResolveAsync(workspaceId, CurrentUserId, cancellationToken);
        if (role < WorkspaceRole.ReadOnly) return NotFound();
        var node = await db.FileNodes.AsNoTracking().SingleOrDefaultAsync(item => item.Id == nodeId
            && item.WorkspaceId == workspaceId && item.DeletedAt == null && item.ParentId != null,
            cancellationToken);
        // Match FileNodesController.GetNode: resolve identity and the authorized canonical path through
        // the recursive CTE so deleted/inactive ancestors fail closed without a per-level cutoff.
        if (node is null || await tree.CanonicalPathAsync(workspaceId, node.Id, cancellationToken) is null)
            return NotFound();
        return await ServeFileNodeAsync(workspaceId, node, cancellationToken);
    }

    private async Task<IActionResult> ServeFileNodeAsync(Guid workspaceId, FileNode node, CancellationToken cancellationToken)
    {
        if (node.Kind == FileNodeKind.Folder || node.CurrentRevisionId is null) return NotFound();
        AuditRequestData.RecordResource(HttpContext, "document", node.Id, workspaceId);
        var revision = await db.FileRevisions.AsNoTracking().SingleAsync(
            item => item.Id == node.CurrentRevisionId && item.FileNodeId == node.Id, cancellationToken);
        // Bind the returned body to the node identity only AFTER authorization succeeds: denied
        // restricted nodes must remain indistinguishable from missing nodes (no header leak).
        Response.Headers["X-Cairn-Node-Id"] = node.Id.ToString("D");
        var tag = Tag(revision.Id);
        var isAttachment = node.Kind == FileNodeKind.Asset
            && FileContentValidator.IsAttachmentName(node.Name);
        // 原 PDF 也必须强制下载：否则直接导航文件 URL 会触发浏览器原生
        // PDF viewer，绕过 ADR-0001 的受控查看路径（codex review R12）。
        var viewerDocument = node.Kind == FileNodeKind.Asset
            && Path.GetExtension(node.Name).ToLowerInvariant() == ".pdf";
        var forceDownload = isAttachment || viewerDocument;
        Response.Headers.ETag = tag;
        Response.Headers.CacheControl = "no-store";
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers.AcceptRanges = "bytes";
        if (forceDownload)
            Response.Headers.ContentSecurityPolicy = PreviewResponsePolicy.Download;
        else if (node.Kind is FileNodeKind.Image or FileNodeKind.Asset)
            Response.Headers.ContentSecurityPolicy = PreviewResponsePolicy.Media;
        // Range 续读必须绑定当前版本；版本失配直接中止，不拼接旧版本与新版本字节。
        if (Request.Headers.ContainsKey("Range") && !string.IsNullOrEmpty(Request.Headers.IfMatch)
            && Request.Headers.IfMatch.ToString() != tag)
            return StatusCode(StatusCodes.Status412PreconditionFailed,
                new { error = "revision_conflict", currentRevisionId = revision.Id });
        Stream stream;
        try { stream = blobs.OpenRead(revision.BlobKey); }
        catch (FileNotFoundException) { return Problem(statusCode: 503, title: "Stored file is unavailable."); }
        var contentType = node.Kind is FileNodeKind.Markdown or FileNodeKind.Html
            ? "text/plain; charset=utf-8" : revision.ContentType;
        var file = forceDownload
            ? File(stream, isAttachment ? "application/octet-stream" : contentType,
                fileDownloadName: node.Name, enableRangeProcessing: true)
            : File(stream, contentType, enableRangeProcessing: true);
        file.EntityTag = new Microsoft.Net.Http.Headers.EntityTagHeaderValue(tag);
        return file;
    }

    [Authorize]
    [HttpPut("{**path}")]
    // Kestrel 默认 MaxRequestBodySize 约 30,000,000 字节，会先于应用分类限额拒绝
    // 100 MiB 附件（TestServer 不走 Kestrel，因此看不到）。仅对上传端点放宽到
    // 与 nginx 128m 一致的 128 MiB，其它端点仍保持宿主默认（codex review R1）。
    [RequestSizeLimit(128L * 1024 * 1024)]
    [Cairn.Server.Identity.BrowserAntiforgery]
    public async Task<IActionResult> PutFile(Guid workspaceId, string? path, CancellationToken cancellationToken)
    {
        var role = await ResolveWriteRoleAsync(workspaceId, cancellationToken);
        if (role < WorkspaceRole.ReadOnly) return NotFound();
        if (role < WorkspaceRole.ReadWrite) return Forbid();
        var segments = FilePath.Parse(path);
        if (segments is null) return UnprocessableEntity();
        var name = segments[^1];
        var limit = FileContentValidator.LimitFor(name);
        var (stageError, staged) = await StageUploadAsync(name, limit, cancellationToken);
        if (stageError is not null) return stageError;

        using (staged)
        {
            // 断网重试的创建请求必须在「路径已存在 -> 替换」分支之前判定幂等，
            // 否则会被 ReplaceAsync 要求 If-Match 并返回 428，客户端无法确认创建结果。
            // 流式上传不持有整份字节，改用已算出的 SHA-256 交给 Sync 侧比对。
            ClientNodeId.TryRead(Request, out var clientId, out var malformedClientId);
            if (malformedClientId) return BadRequest();
            var node = await tree.ResolveAsync(workspaceId, segments, cancellationToken);
            // Conflict resolution binds the path to the document shown in the comparison.
            if (Request.Headers.TryGetValue("X-Cairn-Node-Id", out var expectedNode)
                && (!Guid.TryParse(expectedNode.ToString(), out var expectedId) || node?.Id != expectedId))
                return StatusCode(StatusCodes.Status412PreconditionFailed, new { error = "node_identity_changed" });
            if (clientId is Guid providedId && Request.Headers.IfNoneMatch.ToString() == "*")
            {
                var idempotencyParent = await tree.ResolveAsync(workspaceId, segments[..^1], cancellationToken);
                if (idempotencyParent is not null)
                {
                    var (handled, result) = await ClientNodeId.ResolveExistingAsync(db, providedId,
                        workspaceId, idempotencyParent.Id, name, staged!.Validated.Kind,
                        CurrentUserId!.Value, null, cancellationToken, staged.Hash);
                    if (handled) return result!;
                }
            }

            if (node is not null)
                return await ReplaceAsync(workspaceId, node, name, staged!.Validated,
                    staged.TemporaryPath, staged.Length, staged.Hash, cancellationToken);
            if (Request.Headers.IfNoneMatch.ToString() != "*")
                return StatusCode(StatusCodes.Status428PreconditionRequired);
            var parent = await tree.ResolveAsync(workspaceId, segments[..^1], cancellationToken);
            if (parent is null || CannotBeParent(parent)) return NotFound();
            return await CreateAsync(workspaceId, parent, name, staged!.Validated,
                staged.TemporaryPath, staged.Length, staged.Hash, cancellationToken);
        }
    }

    // §8.2：按节点身份写正文。复用与 PutFile 相同的流式暂存预算、严格解码与 PPTX 容器门禁，
    // 确保按 nodeId 覆盖正文不存在大小/格式/宏/外链旁路（F-11）。
    [Authorize]
    [HttpPut("nodes/{nodeId:guid}/content")]
    [RequestSizeLimit(128L * 1024 * 1024)]
    [Cairn.Server.Identity.BrowserAntiforgery]
    public async Task<IActionResult> PutNodeContent(Guid workspaceId, Guid nodeId,
        CancellationToken cancellationToken)
    {
        var role = await ResolveWriteRoleAsync(workspaceId, cancellationToken);
        if (role < WorkspaceRole.ReadOnly) return NotFound();
        if (role < WorkspaceRole.ReadWrite) return Forbid();
        var node = await db.FileNodes.AsNoTracking().SingleOrDefaultAsync(item => item.Id == nodeId
            && item.WorkspaceId == workspaceId && item.DeletedAt == null, cancellationToken);
        if (node is null || node.Kind == FileNodeKind.Folder) return NotFound();

        var limit = FileContentValidator.LimitFor(node.Name);
        var (stageError, staged) = await StageUploadAsync(node.Name, limit, cancellationToken);
        if (stageError is not null) return stageError;

        using (staged)
            return await ReplaceAsync(workspaceId, node, node.Name, staged!.Validated,
                staged.TemporaryPath, staged.Length, staged.Hash, cancellationToken);
    }

    private async Task<WorkspaceRole> ResolveWriteRoleAsync(Guid workspaceId, CancellationToken cancellationToken)
    {
        var (workspace, role) = await access.ResolveAsync(workspaceId, CurrentUserId, cancellationToken);
        return role;
    }

    private async Task<(IActionResult? Error, StagedUpload? Staged)> StageUploadAsync(
        string name, long limit, CancellationToken cancellationToken)
    {
        if (FileContentValidator.IsBannedName(name))
            return (BadRequest(new { error = "unsupported_format" }), null);
        var extension = Path.GetExtension(name).ToLowerInvariant();
        if (Request.ContentLength > limit)
            return (StatusCode(StatusCodes.Status413PayloadTooLarge), null);
        // 未知长度按分类上限预留，保证 chunked 请求也受暂存总量 / 并发门禁约束（R6）。
        var reserve = Request.ContentLength is long declared ? Math.Min(declared, limit) : limit;
        if (!await staging.TryAcquireAsync(reserve, cancellationToken))
        {
            Response.Headers.RetryAfter = "5";
            return (StatusCode(StatusCodes.Status429TooManyRequests,
                new { error = "upload_staging_busy" }), null);
        }

        // 流式暂存：请求体不整体进内存，大附件也只占用固定缓冲与私有 0600 磁盘暂存。
        var stagingRoot = Path.Combine(
            configuration["Blob:RootPath"] is { Length: > 0 } root ? Path.GetFullPath(root) : Path.GetTempPath(),
            ".upload-staging");
        Cairn.Server.Hosting.DataDirectory.CreatePrivate(stagingRoot);
        var temporary = Path.Combine(stagingRoot,
            "kb-upload-" + Guid.NewGuid().ToString("N") + ".tmp");
        var lease = new StagedUpload(staging, reserve, temporary);
        try
        {
            long length = 0;
            var head = new byte[64];
            var headLength = 0;
            var tail = new byte[2];
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                BufferSize = 81920, Options = FileOptions.Asynchronous
            };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = Cairn.Server.Hosting.DataDirectory.FileMode;
            await using (var destination = new FileStream(temporary, options))
            {
                var buffer = new byte[81920];
                while (true)
                {
                    var read = await Request.Body.ReadAsync(buffer, cancellationToken);
                    if (read == 0) break;
                    length += read;
                    if (length > limit)
                    {
                        lease.Dispose();
                        return (StatusCode(StatusCodes.Status413PayloadTooLarge), null);
                    }
                    if (headLength < head.Length)
                    {
                        var take = Math.Min(read, head.Length - headLength);
                        buffer.AsSpan(0, take).CopyTo(head.AsSpan(headLength));
                        headLength += take;
                    }
                    if (read >= 2) { tail[0] = buffer[read - 2]; tail[1] = buffer[read - 1]; }
                    else if (read == 1) { tail[0] = tail[1]; tail[1] = buffer[0]; }
                    await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
                await destination.FlushAsync(cancellationToken);
            }
            if (extension is ".md" or ".html")
            {
                try { FileContentValidator.StrictDecode(await System.IO.File.ReadAllBytesAsync(temporary, cancellationToken)); }
                catch (DecoderFallbackException)
                {
                    lease.Dispose();
                    return (UnprocessableEntity(new { error = "unsupported_format" }), null);
                }
            }
            var validated = FileContentValidator.Validate(name, Request.ContentType,
                head.AsSpan(0, headLength), tail.AsSpan(0, (int)Math.Min(2, length)), length);
            if (validated is null)
            {
                lease.Dispose();
                return (UnprocessableEntity(new { error = "unsupported_format" }), null);
            }
            if (length > validated.Value.MaxBytes)
            {
                lease.Dispose();
                return (StatusCode(StatusCodes.Status413PayloadTooLarge), null);
            }
            if (extension == ".pptx")
            {
                await using var package = new FileStream(temporary, FileMode.Open, FileAccess.Read,
                    FileShare.Read, 81920, FileOptions.Asynchronous);
                if (!FileContentValidator.ValidatePptxContainer(package))
                {
                    lease.Dispose();
                    return (UnprocessableEntity(new { error = "invalid_pptx_package" }), null);
                }
            }
            string hash;
            await using (var source = new FileStream(temporary, FileMode.Open, FileAccess.Read,
                FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                using var sha = SHA256.Create();
                hash = Convert.ToHexStringLower(await sha.ComputeHashAsync(source, cancellationToken));
            }
            lease.Populate(validated.Value, length, hash);
            return (null, lease);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private sealed class StagedUpload(UploadStagingBudget budget, long reserve, string temporaryPath) : IDisposable
    {
        private int _disposed;
        public string TemporaryPath { get; } = temporaryPath;
        public long Length { get; private set; }
        public string Hash { get; private set; } = string.Empty;
        public ValidatedFile Validated { get; private set; }

        public void Populate(ValidatedFile validated, long length, string hash)
        {
            Validated = validated;
            Length = length;
            Hash = hash;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            budget.Release(reserve);
            try { if (System.IO.File.Exists(TemporaryPath)) System.IO.File.Delete(TemporaryPath); }
            catch (IOException) { /* 暂存清理失败不影响已提交结果 */ }
        }
    }

    private async Task<IActionResult> CreateAsync(Guid workspaceId, FileNode parent, string name,
        ValidatedFile type, string temporary, long length, string hash, CancellationToken cancellationToken)
    {
        // 桌面离线客户端自带节点 ID 时，重放创建请求必须幂等；
        // 流式路径用已算好的 SHA-256 代替整份字节做内容一致性判定。
        ClientNodeId.TryRead(Request, out var clientId, out var malformedNodeId);
        if (malformedNodeId) return BadRequest();
        if (clientId is Guid providedId)
        {
            var (handled, result) = await ClientNodeId.ResolveExistingAsync(db, providedId,
                workspaceId, parent.Id, name, type.Kind, CurrentUserId!.Value,
                null, cancellationToken, hash);
            if (handled) return result!;
        }

        var outcome = await revisionWriter.CreateNewNodeAsync(
            workspaceId,
            clientId,
            parent.Id,
            name,
            type.Kind,
            type.ContentType,

            length,
            hash,
            CurrentUserId!.Value,
            User,
            async (blobKey, ct) =>
            {
                await using var source = new FileStream(temporary, FileMode.Open, FileAccess.Read,
                    FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await blobs.PutAsync(blobKey, source, ct);
            },
            cancellationToken);

        return outcome.Status switch
        {
            CreateNodeStatus.ParentNotFound => NotFound(),
            CreateNodeStatus.PathConflict => Conflict(new { error = "path_conflict" }),
            CreateNodeStatus.TreeConflict => Conflict(new { error = "tree_conflict" }),
            CreateNodeStatus.Created => CreatedResult(outcome.Node!, outcome.Revision!),
            _ => throw new InvalidOperationException($"Unexpected create outcome: {outcome.Status}")
        };
    }

    private IActionResult CreatedResult(FileNode node, FileRevision revision)
    {
        Response.Headers.ETag = Tag(revision.Id);
        return StatusCode(StatusCodes.Status201Created, WriteResult(node, revision.Id));
    }

    private static object WriteResult(FileNode node, Guid revisionId)
        => new { node.Id, revisionId, node.ParentId, node.TreeVersion, node.SortOrder };

    private async Task<IActionResult> ReplaceAsync(Guid workspaceId, FileNode node, string name,
        ValidatedFile type, string temporary, long length, string hash, CancellationToken cancellationToken)
    {
        if (node.Kind != type.Kind || node.CurrentRevisionId is null
            || !string.Equals(Path.GetExtension(node.Name), type.Extension, StringComparison.OrdinalIgnoreCase))
            return Conflict(new { error = "type_conflict" });
        var currentTag = Tag(node.CurrentRevisionId.Value);
        if (string.IsNullOrEmpty(Request.Headers.IfMatch)) return StatusCode(StatusCodes.Status428PreconditionRequired);
        if (Request.Headers.IfMatch.ToString() != currentTag)
        {
            Response.Headers.ETag = currentTag;
            return StatusCode(StatusCodes.Status412PreconditionFailed,
                new { error = "revision_conflict", currentRevisionId = node.CurrentRevisionId });
        }
        var current = await db.FileRevisions.AsNoTracking().SingleAsync(
            item => item.Id == node.CurrentRevisionId, cancellationToken);
        if (current.Sha256 == hash && current.ContentType == type.ContentType)
        {
            Response.Headers.ETag = currentTag;
            Response.Headers["X-Cairn-Node-Id"] = node.Id.ToString("D");
            return Ok(WriteResult(node, current.Id));
        }

        var outcome = await revisionWriter.AdvanceExistingAsync(
            workspaceId,
            node,
            node.CurrentRevisionId.Value,
            type.ContentType,

            length,
            hash,
            CurrentUserId!.Value,
            User,
            async (blobKey, ct) =>
            {
                await using var source = new FileStream(temporary, FileMode.Open, FileAccess.Read,
                    FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await blobs.PutAsync(blobKey, source, ct);
            },
            cancellationToken);

        switch (outcome.Status)
        {
            case AdvanceRevisionStatus.NodeNotFound:
                return NotFound();
            case AdvanceRevisionStatus.Conflict:
                if (outcome.CurrentRevisionId is Guid latestId)
                    Response.Headers.ETag = Tag(latestId);
                return StatusCode(StatusCodes.Status412PreconditionFailed,
                    new { error = "revision_conflict", currentRevisionId = outcome.CurrentRevisionId });
            case AdvanceRevisionStatus.TreeConflict:
                return Conflict(new { error = "tree_conflict" });
            case AdvanceRevisionStatus.Updated:
                Response.Headers.ETag = Tag(outcome.Revision!.Id);
                Response.Headers["X-Cairn-Node-Id"] = node.Id.ToString("D");
                return Ok(WriteResult(node, outcome.Revision.Id));
            default:
                throw new InvalidOperationException($"Unexpected advance outcome: {outcome.Status}");
        }
    }

    private static string Tag(Guid revisionId) => $"\"{revisionId:N}\"";
}
