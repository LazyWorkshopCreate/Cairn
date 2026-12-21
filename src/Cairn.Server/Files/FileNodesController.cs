using System.ComponentModel.DataAnnotations;
using System.Data;
using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Cairn.Server.Audit;
using Cairn.Server.Data;
using Cairn.Server.Indexing;
using Cairn.Server.Sync;
using Cairn.Server.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Cairn.Server.Files;

[ApiController]
[Authorize]
[Route("v1/workspaces/{workspaceId:guid}/files")]
public sealed class FileNodesController(
    CairnDbContext db, WorkspaceAccessService access, FileTreeService tree, TimeProvider clock,
    SearchDocumentWriter? searchDocs = null
) : ControllerBase
{
    private SearchDocumentWriter SearchDocs => searchDocs ?? new SearchDocumentWriter(db, CjkBigramSearchTokenizer.Default);
    private Guid UserId => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    [HttpGet("nodes/{nodeId:guid}")]

    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> GetNode(Guid workspaceId, Guid nodeId, CancellationToken cancellationToken)
    {
        var currentUserId = Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : (Guid?)null;
        var (_, role) = await access.ResolveAsync(workspaceId, currentUserId, cancellationToken);
        if (role < WorkspaceRole.ReadOnly) return NotFound();
        var node = await db.FileNodes.AsNoTracking().SingleOrDefaultAsync(item => item.Id == nodeId
            && item.WorkspaceId == workspaceId && item.DeletedAt == null && item.ParentId != null,
            cancellationToken);
        // Resolve identity and the authorized canonical path together in one CTE: a deep link that
        // only knows the node ID can open the right file in one request, and a moved node can never
        // be bound to a stale/reused hinted path (SOL-R2-04).
        var path = node is null ? null : await tree.CanonicalPathAsync(workspaceId, node.Id, cancellationToken);
        if (node is null || path is null)
            return NotFound();
        AuditRequestData.RecordResource(HttpContext, node.Kind == FileNodeKind.Folder ? "folder" : "document", node.Id, workspaceId);
        Response.Headers.ETag = Tag(node.TreeVersion);
        return Ok(new { node.Id, node.ParentId, node.Name, node.Kind, node.Description, node.Tags,
            node.TreeVersion, node.CurrentRevisionId, path });
    }

    [HttpPut("nodes/{nodeId:guid}/metadata")]
    [Cairn.Server.Identity.BrowserAntiforgery]
    public async Task<IActionResult> SetMetadata(Guid workspaceId, Guid nodeId,
        [FromBody] FileMetadataRequest request, CancellationToken cancellationToken)
    {
        var role = await ResolveWriteRoleAsync(workspaceId, cancellationToken);
        if (role < WorkspaceRole.ReadOnly) return NotFound();
        if (role < WorkspaceRole.ReadWrite) return Forbid();
        var metadata = HumanMetadata.Validate(request.Description, request.Tags);
        if (metadata is null) return UnprocessableEntity();
        var node = await db.FileNodes.AsNoTracking().SingleOrDefaultAsync(item => item.Id == nodeId
            && item.WorkspaceId == workspaceId && item.DeletedAt == null && item.ParentId != null,
            cancellationToken);
        if (node is null || !await tree.IsActiveNodeAsync(workspaceId, node.Id, cancellationToken))
            return NotFound();
        if (string.IsNullOrEmpty(Request.Headers.IfMatch)) return StatusCode(428);
        if (Request.Headers.IfMatch.ToString() != Tag(node.TreeVersion))
        {
            Response.Headers.ETag = Tag(node.TreeVersion);
            return StatusCode(412, new { error = "revision_conflict", currentVersion = node.TreeVersion });
        }
        var changed = await SearchDocumentWriter.ExecuteAtomicAsync(db, async ct =>
        {
            await FileSearchChunkMaintenance.LockWorkspaceAsync(db, workspaceId, ct);
            var updated = await db.FileNodes.Where(item => item.Id == nodeId && item.WorkspaceId == workspaceId
                    && item.TreeVersion == node.TreeVersion && item.DeletedAt == null)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.Description, metadata.Value.Description)
                    .SetProperty(item => item.Tags, metadata.Value.Tags)
                    .SetProperty(item => item.TreeVersion, item => item.TreeVersion + 1), ct);
            if (updated == 1 && node.Kind != FileNodeKind.Folder)
                await SearchDocs.UpsertFileNodeAsync(nodeId, ct);
            return updated;
        }, cancellationToken);
        if (changed != 1) return StatusCode(412, new { error = "revision_conflict" });
        Response.Headers.ETag = Tag(node.TreeVersion + 1);
        return Ok(new { node.Id, metadata.Value.Description, metadata.Value.Tags,
            treeVersion = node.TreeVersion + 1 });
    }

    [HttpPost("folders")]
    [Cairn.Server.Identity.BrowserAntiforgery]
    public async Task<IActionResult> CreateFolder(Guid workspaceId, [FromBody] CreateFolderRequest request,
        CancellationToken cancellationToken)
    {
        var role = await ResolveWriteRoleAsync(workspaceId, cancellationToken);
        if (role < WorkspaceRole.ReadOnly) return NotFound();
        if (role < WorkspaceRole.ReadWrite) return Forbid();
        if (!FilePath.ValidName(request.Name)) return UnprocessableEntity();
        if (Request.Headers.IfNoneMatch.ToString() != "*") return StatusCode(428);

        ClientNodeId.TryRead(Request, out var clientId, out var malformedNodeId);
        if (malformedNodeId) return BadRequest();
        try
        {
            return await SerializableRetry.ExecuteAsync<IActionResult>(db, async (transaction, ct) =>
            {
                await FileSearchChunkMaintenance.LockWorkspaceAsync(db, workspaceId, ct);
                var parent = await db.FileNodes.AsNoTracking().SingleOrDefaultAsync(item => item.Id == request.ParentId
                    && item.WorkspaceId == workspaceId && item.Kind != FileNodeKind.Image && item.Kind != FileNodeKind.Asset && item.DeletedAt == null,
                    ct);
                if (parent is null) return NotFound();
                var placement = await tree.PlacementErrorAsync(workspaceId, parent.Id, null, ct);
                if (placement is not null)
                    return placement == "not_found" ? NotFound() : UnprocessableEntity(new { error = placement });
                if (clientId is Guid providedId)
                {
                    var (handled, result) = await ClientNodeId.ResolveExistingAsync(db, providedId,
                        workspaceId, parent.Id, request.Name, FileNodeKind.Folder, UserId, null, ct);
                    if (handled) return result!;
                }
                var node = new FileNode
                {
                    Id = clientId ?? Guid.NewGuid(),
                    WorkspaceId = workspaceId, ParentId = parent.Id, Name = request.Name,
                    NormalizedName = FilePath.Normalize(request.Name), Kind = FileNodeKind.Folder,
                    CreatedAt = clock.GetUtcNow(),
                    SortOrder = (await db.FileNodes.Where(item => item.ParentId == parent.Id && item.DeletedAt == null)
                        .Select(item => (long?)item.SortOrder).MaxAsync(ct) ?? 0) + 1024
                };
                db.FileNodes.Add(node);
                try
                {
                    await db.SaveChangesAsync(ct);
                    await transaction.CommitAsync(ct);
                }
                catch (DbUpdateException exception) when (UniqueConflict(exception))
                {
                    return Conflict(new { error = "path_conflict" });
                }
                Response.Headers.ETag = Tag(node.TreeVersion);
                return StatusCode(201, new { node.Id, node.Name, node.ParentId, node.TreeVersion });
            }, cancellationToken);
        }
        catch (Exception exception) when (SerializableRetry.IsSerializationFailure(exception))
        {
            return Conflict(new { error = "tree_conflict" });
        }
    }

    [HttpPatch("nodes/{nodeId:guid}")]
    [Cairn.Server.Identity.BrowserAntiforgery]
    public async Task<IActionResult> MoveOrRename(Guid workspaceId, Guid nodeId, [FromBody] MoveNodeRequest request,
        CancellationToken cancellationToken)
    {
        var role = await ResolveWriteRoleAsync(workspaceId, cancellationToken);
        if (role < WorkspaceRole.ReadOnly) return NotFound();
        if (role < WorkspaceRole.ReadWrite) return Forbid();
        if (!FilePath.ValidName(request.Name)) return UnprocessableEntity();
        if (string.IsNullOrEmpty(Request.Headers.IfMatch)) return StatusCode(428);

        try
        {
            return await SerializableRetry.ExecuteAsync<IActionResult>(db, async (transaction, ct) =>
            {
                await FileSearchChunkMaintenance.LockWorkspaceAsync(db, workspaceId, ct);
                var node = await db.FileNodes.AsNoTracking().SingleOrDefaultAsync(item => item.Id == nodeId
                    && item.WorkspaceId == workspaceId && item.DeletedAt == null, ct);
                if (node is null || node.ParentId is null || !await tree.IsActiveNodeAsync(workspaceId, node.Id, ct))
                    return NotFound();
                if (!FilePath.ValidNameForKind(request.Name, node.Kind)) return UnprocessableEntity(new { error = "type_conflict" });
                // Asset 改名不得改变扩展名：否则附件可改名为 .pdf 进入 viewer，或可查看资产
                // 被改成附件格式而字节从未重新校验（codex review R3）。
                if (node.Kind == FileNodeKind.Asset
                    && !string.Equals(Path.GetExtension(node.Name), Path.GetExtension(request.Name),
                        StringComparison.OrdinalIgnoreCase))
                    return UnprocessableEntity(new { error = "extension_conflict" });
                if (Request.Headers.IfMatch.ToString() != Tag(node.TreeVersion))
                {
                    Response.Headers.ETag = Tag(node.TreeVersion);
                    return StatusCode(412, new { error = "revision_conflict", currentVersion = node.TreeVersion });
                }
                var parent = await db.FileNodes.AsNoTracking().SingleOrDefaultAsync(item => item.Id == request.ParentId
                    && item.WorkspaceId == workspaceId && item.Kind != FileNodeKind.Image && item.Kind != FileNodeKind.Asset && item.DeletedAt == null,
                    ct);
                if (parent is null) return NotFound();
                var placementError = await tree.PlacementErrorAsync(workspaceId, parent.Id, node.Id, ct);
                if (placementError is not null)
                    return placementError == "not_found" ? NotFound() : UnprocessableEntity(new { error = placementError });
                try
                {
                    var changed = await db.FileNodes.Where(item => item.Id == nodeId && item.WorkspaceId == workspaceId
                            && item.TreeVersion == node.TreeVersion && item.DeletedAt == null)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(item => item.ParentId, request.ParentId)
                            .SetProperty(item => item.Name, request.Name)
                            .SetProperty(item => item.NormalizedName, FilePath.Normalize(request.Name))
                            .SetProperty(item => item.TreeVersion, item => item.TreeVersion + 1), ct);
                    if (changed != 1) return StatusCode(412, new { error = "revision_conflict" });
                    if (node.Name != request.Name || node.ParentId != request.ParentId)
                        await SearchDocs.RefreshFileSubtreePathsAsync(nodeId, ct);
                    await transaction.CommitAsync(ct);
                }
                catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
                {
                    return Conflict(new { error = "path_conflict" });
                }
                Response.Headers.ETag = Tag(node.TreeVersion + 1);
                return Ok(new { node.Id, treeVersion = node.TreeVersion + 1,
                    referencesMayBreak = node.Name != request.Name || node.ParentId != request.ParentId });
            }, cancellationToken);
        }
        catch (Exception exception) when (SerializableRetry.IsSerializationFailure(exception))
        {
            return Conflict(new { error = "tree_conflict" });
        }
    }

    [HttpPatch("nodes/{nodeId:guid}/position")]
    [Cairn.Server.Identity.BrowserAntiforgery]
    public async Task<IActionResult> Position(Guid workspaceId, Guid nodeId, [FromBody] PositionNodeRequest request,
        CancellationToken cancellationToken)
    {
        var role = await ResolveWriteRoleAsync(workspaceId, cancellationToken);
        if (role < WorkspaceRole.ReadOnly) return NotFound();
        if (role < WorkspaceRole.ReadWrite) return Forbid();
        if (string.IsNullOrEmpty(Request.Headers.IfMatch)) return StatusCode(428);

        try
        {
            return await SerializableRetry.ExecuteAsync<IActionResult>(db, async (transaction, ct) =>
            {
                await FileSearchChunkMaintenance.LockWorkspaceAsync(db, workspaceId, ct);
                var node = await db.FileNodes.SingleOrDefaultAsync(item => item.Id == nodeId
                    && item.WorkspaceId == workspaceId && item.DeletedAt == null, ct);
                if (node is null || node.ParentId is null || !await tree.IsActiveNodeAsync(workspaceId, node.Id, ct))
                    return NotFound();
                if (Request.Headers.IfMatch.ToString() != Tag(node.TreeVersion))
                {
                    Response.Headers.ETag = Tag(node.TreeVersion);
                    return StatusCode(412, new { error = "revision_conflict", currentVersion = node.TreeVersion });
                }
                var parent = await db.FileNodes.AsNoTracking().SingleOrDefaultAsync(item => item.Id == request.ParentId
                    && item.WorkspaceId == workspaceId && item.Kind != FileNodeKind.Image && item.Kind != FileNodeKind.Asset && item.DeletedAt == null,
                    ct);
                if (parent is null) return NotFound();
                var placementError = await tree.PlacementErrorAsync(workspaceId, parent.Id, node.Id, ct);
                if (placementError is not null)
                    return placementError == "not_found" ? NotFound() : UnprocessableEntity(new
                        { error = placementError == "folder_cycle" ? "node_cycle" : placementError });
                if (node.ParentId != request.ParentId && await db.FileNodes.AnyAsync(item => item.ParentId == request.ParentId
                    && item.WorkspaceId == workspaceId && item.NormalizedName == node.NormalizedName
                    && item.DeletedAt == null, ct)) return Conflict(new { error = "path_conflict" });

                var destination = await db.FileNodes.Where(item => item.ParentId == request.ParentId
                        && item.WorkspaceId == workspaceId && item.DeletedAt == null)
                    .OrderBy(item => item.SortOrder).ThenBy(item => item.Name).ToListAsync(ct);
                destination.RemoveAll(item => item.Id == nodeId);
                var index = request.BeforeId is null ? destination.Count : destination.FindIndex(item => item.Id == request.BeforeId);
                if (index < 0) return UnprocessableEntity(new { error = "invalid_position" });
                destination.Insert(index, node);
                for (var i = 0; i < destination.Count; i++) destination[i].SortOrder = (i + 1L) * 1024;
                if (node.ParentId != request.ParentId)
                {
                    var source = await db.FileNodes.Where(item => item.ParentId == node.ParentId
                            && item.WorkspaceId == workspaceId && item.DeletedAt == null && item.Id != nodeId)
                        .OrderBy(item => item.SortOrder).ThenBy(item => item.Name).ToListAsync(ct);
                    for (var i = 0; i < source.Count; i++) source[i].SortOrder = (i + 1L) * 1024;
                }
                var moved = node.ParentId != request.ParentId;
                node.ParentId = request.ParentId;
                node.TreeVersion++;
                await db.SaveChangesAsync(ct);
                if (moved)
                    await SearchDocs.RefreshFileSubtreePathsAsync(nodeId, ct);
                await transaction.CommitAsync(ct);
                Response.Headers.ETag = Tag(node.TreeVersion);
                return Ok(new { node.Id, node.TreeVersion, referencesMayBreak = moved });
            }, cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState is PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.SerializationFailure)
        {
            return Conflict(new { error = "tree_conflict" });
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.SerializationFailure })
        {
            return Conflict(new { error = "tree_conflict" });
        }
    }

    [HttpDelete("nodes/{nodeId:guid}")]
    [Cairn.Server.Identity.BrowserAntiforgery]
    public async Task<IActionResult> DeleteNode(Guid workspaceId, Guid nodeId, CancellationToken cancellationToken)
    {
        try { return await DeleteNodeCoreAsync(workspaceId, nodeId, cancellationToken); }
        catch (Exception exception) when (SerializableRetry.IsSerializationFailure(exception))
        {
            // 序列化隔离下并发提交会抛 SQLSTATE 40001；必须转成客户端可处理的冲突，
            // 不能让一次普通的并发编辑变成 500。
            return StatusCode(StatusCodes.Status409Conflict, new { error = "tree_conflict" });
        }
    }

    private async Task<IActionResult> DeleteNodeCoreAsync(Guid workspaceId, Guid nodeId,
        CancellationToken cancellationToken)
    {
        var role = await ResolveWriteRoleAsync(workspaceId, cancellationToken);
        if (role < WorkspaceRole.ReadOnly) return NotFound();
        if (role < WorkspaceRole.ReadWrite) return Forbid();
        if (string.IsNullOrEmpty(Request.Headers.IfMatch)) return StatusCode(428);

        // 序列化隔离 + 把预期 revision 放进 UPDATE 条件：正文替换不递增 TreeVersion，
        // 只校验版本会让「检查通过后他人提交新正文」仍被静默删除（§8.2）。
        return await SerializableRetry.ExecuteAsync<IActionResult>(db, async (transaction, ct) =>
        {
            await FileSearchChunkMaintenance.LockWorkspaceAsync(db, workspaceId, ct);
            var node = await db.FileNodes.AsNoTracking().SingleOrDefaultAsync(item => item.Id == nodeId
                && item.WorkspaceId == workspaceId && item.DeletedAt == null, ct);
            if (node is null || node.ParentId is null) return NotFound();
            var (revisionConflict, expectedRevision) = await ValidateDeleteAsync(
                workspaceId, nodeId, node, ct);
            if (revisionConflict is not null) return revisionConflict;
            if (Request.Headers.IfMatch.ToString() != Tag(node.TreeVersion))
            {
                Response.Headers.ETag = Tag(node.TreeVersion);
                return StatusCode(412, new { error = "revision_conflict", currentVersion = node.TreeVersion });
            }
            var now = clock.GetUtcNow();
            var rootQuery = db.FileNodes.Where(item => item.Id == nodeId
                && item.TreeVersion == node.TreeVersion && item.DeletedAt == null);
            if (expectedRevision is Guid guardedRevision)
                rootQuery = rootQuery.Where(item => item.CurrentRevisionId == guardedRevision);
            var deletedRoot = await rootQuery.ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.DeletedAt, now)
                .SetProperty(item => item.TreeVersion, item => item.TreeVersion + 1), ct);
            if (deletedRoot != 1)
            {
                var latest = await db.FileNodes.AsNoTracking().Where(item => item.Id == nodeId)
                    .Select(item => new { item.TreeVersion, item.CurrentRevisionId })
                    .SingleOrDefaultAsync(ct);
                if (expectedRevision is Guid guard && latest?.CurrentRevisionId != guard)
                    return StatusCode(StatusCodes.Status409Conflict,
                        new { error = "local_delete_remote_edit", currentRevisionId = latest?.CurrentRevisionId });
                return StatusCode(StatusCodes.Status412PreconditionFailed,
                    new { error = "revision_conflict", currentVersion = latest?.TreeVersion });
            }
            FormattableString command = $"WITH RECURSIVE descendants AS (SELECT \"Id\" FROM file_nodes WHERE \"ParentId\" = {nodeId} UNION ALL SELECT child.\"Id\" FROM file_nodes child JOIN descendants parent ON child.\"ParentId\" = parent.\"Id\") UPDATE file_nodes SET \"DeletedAt\" = {now}, \"TreeVersion\" = \"TreeVersion\" + 1 WHERE \"Id\" IN (SELECT \"Id\" FROM descendants) AND \"DeletedAt\" IS NULL";
            await db.Database.ExecuteSqlInterpolatedAsync(command, ct);
            await FileSearchChunkMaintenance.DeleteSubtreeAsync(db, nodeId, ct);
            await SearchDocs.DeleteFileSubtreeAsync(nodeId, ct);
            await transaction.CommitAsync(ct);
            return NoContent();
        }, cancellationToken);
    }

    private async Task<WorkspaceRole> ResolveWriteRoleAsync(Guid workspaceId, CancellationToken ct)
    {
        var (workspace, role) = await access.ResolveAsync(workspaceId, UserId, ct);
        return role;
    }

    private async Task<(IActionResult? Error, Guid? ExpectedRevision)> ValidateDeleteAsync(
        Guid workspaceId, Guid nodeId, FileNode node, CancellationToken cancellationToken)
    {
        const string fingerprintVersion = "v2.";
        var revisionHeader = Request.Headers["X-Expected-Revision"].ToString();
        var sinceHeader = Request.Headers["X-Expected-Subtree-Before"].ToString();
        var fingerprintHeader = Request.Headers["X-Expected-Subtree-Fingerprint"].ToString().Trim();
        Guid? expectedRevision = null;
        DateTimeOffset? since = null;
        if (!string.IsNullOrWhiteSpace(revisionHeader))
        {
            if (!TryParseRevisionTag(revisionHeader, out var parsed))
                return (BadRequest(new { error = "invalid_expected_revision" }), null);
            if (node.CurrentRevisionId is Guid current && current != parsed)
                return (StatusCode(StatusCodes.Status409Conflict,
                    new { error = "local_delete_remote_edit", currentRevisionId = node.CurrentRevisionId }), null);
            var baseline = await db.FileRevisions.AsNoTracking()
                .SingleOrDefaultAsync(item => item.Id == parsed, cancellationToken);
            // 不能静默跳过：无效基线会让所有子树检查失效。
            if (baseline is null)
                return (BadRequest(new { error = "unknown_expected_revision" }), null);
            // 文件夹的 CurrentRevisionId 恒为 null，revision 只能作时间基线，
            // 不能作为根节点 UPDATE 的相等条件，否则删除永远失败。
            if (node.CurrentRevisionId is Guid) expectedRevision = parsed;
            since = baseline.CreatedAt;
        }
        // 文件夹没有 CurrentRevisionId，离线客户端可用时间基线保护级联删除。
        if (!string.IsNullOrWhiteSpace(sinceHeader))
        {
            if (!DateTimeOffset.TryParse(sinceHeader, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedSince))
                return (BadRequest(new { error = "invalid_subtree_baseline" }), null);
            since = since is null || parsedSince > since.Value ? parsedSince : since.Value;
        }
        var hasFingerprint = !string.IsNullOrEmpty(fingerprintHeader);
        // 指纹算法以后可能调整；头值必须显式带版本，避免新旧客户端在同一头下
        // 用不同算法算出不同值却无法区分（v2 = 后代 ID + 当前 revision）。
        if (hasFingerprint && (!fingerprintHeader.StartsWith(fingerprintVersion, StringComparison.Ordinal)
                || fingerprintHeader.Length != fingerprintVersion.Length + 64
                || !fingerprintHeader[fingerprintVersion.Length..].All(Uri.IsHexDigit)))
            return (BadRequest(new { error = "invalid_subtree_fingerprint" }), null);
        if (since is null && !hasFingerprint) return (null, expectedRevision);

        var children = await db.FileNodes.AsNoTracking()
            .Where(item => item.WorkspaceId == workspaceId && item.DeletedAt == null
                && item.ParentId != null)
            .Select(item => new { item.Id, item.ParentId, item.CreatedAt, item.CurrentRevisionId })
            .ToListAsync(cancellationToken);
        var byParent = children.ToLookup(item => item.ParentId!.Value);
        var descendants = new Dictionary<Guid, Guid?>();
        var pending = new Stack<Guid>();
        pending.Push(nodeId);
        while (pending.Count > 0)
        {
            if (descendants.Count >= 20_000)
                return (Problem(statusCode: StatusCodes.Status413PayloadTooLarge,
                    title: "Subtree is too large for a guarded delete."), null);
            var currentId = pending.Pop();
            foreach (var child in byParent[currentId])
                if (descendants.TryAdd(child.Id, child.CurrentRevisionId)) pending.Push(child.Id);
        }
        // 指纹同时覆盖成员与内容：时间无法发现「把已有节点移动进子树」，
        // 只含 ID 的指纹又无法发现后代正文被改写，因此把每个后代的当前 revision
        // 一起纳入。新建/移入/移出/删除改变成员，正文替换改变 revision，二者都改变指纹。
        // 规范 v2：后代按 ID 的 N 格式升序，每项为 "<id>:<currentRevisionId N 或 ->"，
        // 逗号连接后取 SHA-256 小写 hex，头值前缀 "v2."；根节点不计入。
        if (hasFingerprint)
        {
            var actual = fingerprintVersion + SubtreeFingerprint(descendants);
            if (!string.Equals(actual, fingerprintHeader, StringComparison.OrdinalIgnoreCase))
                return (StatusCode(StatusCodes.Status409Conflict,
                    new { error = "local_delete_remote_edit", reason = "subtree_changed" }), null);
        }
        if (since is not null)
        {
            if (children.Any(item => descendants.ContainsKey(item.Id) && item.CreatedAt > since.Value))
                return (StatusCode(StatusCodes.Status409Conflict,
                    new { error = "local_delete_remote_edit", reason = "descendant_node" }), null);
            var descendantIds = descendants.Keys.ToArray();
            if (descendantIds.Length > 0 && await db.FileRevisions.AsNoTracking()
                    .AnyAsync(item => descendantIds.Contains(item.FileNodeId)
                        && item.CreatedAt > since.Value, cancellationToken))
                return (StatusCode(StatusCodes.Status409Conflict,
                    new { error = "local_delete_remote_edit", reason = "descendant_revision" }), null);
        }
        return (null, expectedRevision);
    }

    private static string SubtreeFingerprint(IReadOnlyDictionary<Guid, Guid?> members)
    {
        var canonical = string.Join(",", members
            .Select(item => $"{item.Key:N}:{item.Value?.ToString("N") ?? "-"}")
            .OrderBy(item => item, StringComparer.Ordinal));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static bool TryParseRevisionTag(string value, out Guid revisionId)
    {
        var trimmed = value.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
            trimmed = trimmed[1..^1];
        return Guid.TryParse(trimmed, out revisionId);
    }

    private static string Tag(long version) => $"\"v{version}\"";
    private static bool UniqueConflict(DbUpdateException exception) =>
        exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };

    public sealed record CreateFolderRequest(Guid ParentId, [Required] string Name);
    public sealed record MoveNodeRequest(Guid ParentId, [Required] string Name);
    public sealed record PositionNodeRequest(Guid ParentId, Guid? BeforeId);
    public sealed record FileMetadataRequest(string? Description, string[]? Tags);
}
