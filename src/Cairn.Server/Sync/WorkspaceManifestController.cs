using System.Data;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Cairn.Server.Audit;
using Cairn.Server.Data;
using Cairn.Server.Files;
using Cairn.Server.Indexing;
using Cairn.Server.Identity;
using Cairn.Server.Mcp;
using Cairn.Server.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Sync;

internal sealed record ManifestRevision(Guid Id, string Sha256, long Length, string ContentType,
    DateTimeOffset CreatedAt);

internal sealed record ManifestGenerated(string? Summary, string[] Tags);

internal sealed record ManifestNode(Guid Id, Guid? ParentId, string Name, int Kind, string Description,
    string[] Tags, long TreeVersion, long SortOrder, Guid? CurrentRevisionId,
    ManifestRevision? Revision, ManifestGenerated? Generated);

internal sealed record WorkspaceManifest(Guid WorkspaceId, string Name, string Description, string[] Tags,
    long MetadataVersion, int Role, bool IsPublic, IReadOnlyList<ManifestNode> Nodes,
    IReadOnlyList<string>? CacheRevocationDigests);

[ApiController]

[Route("v1/workspaces/{workspaceId:guid}/sync")]
public sealed class WorkspaceManifestController(
    CairnDbContext db, WorkspaceAccessService access, IConfiguration configuration) : ControllerBase
{
    [HttpGet("manifest")]

    [DesktopSyncTelemetry]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> Manifest(Guid workspaceId, CancellationToken cancellationToken)
    {
        var userId = Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : (Guid?)null;

        // 节点、revision、生成元数据必须在同一一致性快照中读取；REPEATABLE READ
        // 只读事务保证三次批量查询看到同一版本，避免清单内部自相矛盾。
        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.RepeatableRead, cancellationToken);
        var (workspace, role) = await access.ResolveAsync(workspaceId, userId, cancellationToken);
        if (workspace is null || role < WorkspaceRole.ReadOnly) return NotFound();
        var rawNodes = await db.FileNodes.AsNoTracking()
            .Where(item => item.WorkspaceId == workspaceId && item.DeletedAt == null)
            .OrderBy(item => item.ParentId).ThenBy(item => item.SortOrder).ThenBy(item => item.Name)
            .ToListAsync(cancellationToken);
        var nodes = FilterReachableNodes(rawNodes);
        var maxNodes = configuration.GetValue("Desktop:ManifestMaxNodes", 20_000);
        if (nodes.Count > maxNodes)
            return Problem(statusCode: StatusCodes.Status413PayloadTooLarge,
                title: "Workspace manifest is too large.",
                detail: "Choose text-only or on-demand sync for this workspace.");

        var revisionIds = nodes.Where(item => item.CurrentRevisionId is not null)
            .Select(item => item.CurrentRevisionId!.Value).Distinct().ToArray();
        var revisions = revisionIds.Length == 0
            ? new Dictionary<Guid, ManifestRevision>()
            : (await db.FileRevisions.AsNoTracking()
                .Where(item => revisionIds.Contains(item.Id))
                .Select(item => new ManifestRevision(item.Id, item.Sha256, item.Length,
                    item.ContentType, item.CreatedAt))
                .ToListAsync(cancellationToken))
                .ToDictionary(item => item.Id);
        var nodeIds = nodes.Select(item => item.Id).ToArray();
        var projections = nodeIds.Length == 0
            ? new Dictionary<Guid, ManifestProjection>()
            : (await db.FileSearchProjections.AsNoTracking()
                .Where(item => nodeIds.Contains(item.FileNodeId))
                .Select(item => new ManifestProjection(
                    item.FileNodeId,
                    item.TargetRevisionId,
                    item.IndexedRevisionId,
                    item.GeneratedRevisionId,
                    item.PolicyVersion,
                    item.State,
                    item.SecurityScannedAt,
                    item.SecurityRiskLevel,
                    item.LastErrorCode,
                    item.Summary,
                    item.Tags))
                .ToListAsync(cancellationToken))
                .ToDictionary(item => item.FileNodeId);
        await transaction.CommitAsync(cancellationToken);

        var manifestNodes = new List<ManifestNode>(nodes.Count);
        foreach (var node in nodes)
        {
            ManifestRevision? revision = null;
            if (node.CurrentRevisionId is Guid revisionId && revisions.TryGetValue(revisionId, out var stored))
                revision = stored;
            ManifestGenerated? generated = null;
            if (node.CurrentRevisionId is Guid currentRevision
                && projections.TryGetValue(node.Id, out var projection)
                && projection.HasSafeMetadata(currentRevision))
                generated = new ManifestGenerated(projection.Summary, projection.Tags);
            manifestNodes.Add(new ManifestNode(node.Id, node.ParentId, node.Name, (int)node.Kind,
                node.Description, node.Tags, node.TreeVersion, node.SortOrder, node.CurrentRevisionId,
                revision, generated));
        }

        var payload = new WorkspaceManifest(workspace.Id, workspace.Name, workspace.Description,
            workspace.Tags, workspace.MetadataVersion, (int)role, false, manifestNodes, null);
        var (json, etag) = SyncPayload.Serialize(payload);
        var maxBytes = configuration.GetValue("Desktop:ManifestMaxBytes", 8 * 1024 * 1024);
        if (Encoding.UTF8.GetByteCount(json) > maxBytes)
            return Problem(statusCode: StatusCodes.Status413PayloadTooLarge,
                title: "Workspace manifest is too large.",
                detail: "Choose text-only or on-demand sync for this workspace.");
        Response.Headers.ETag = etag;
        Response.Headers.CacheControl = "private, no-cache";
        if (SyncPayload.NotModified(Request, etag)) return StatusCode(StatusCodes.Status304NotModified);
        AuditRequestData.RecordResultCount(HttpContext, manifestNodes.Count);
        return Content(json, "application/json; charset=utf-8");
    }

    private static List<FileNode> FilterReachableNodes(List<FileNode> nodes)
    {
        var byId = nodes.ToDictionary(item => item.Id);
        var memo = new Dictionary<Guid, bool>(nodes.Count);
        var reachable = new List<FileNode>(nodes.Count);
        foreach (var node in nodes)
        {
            if (IsReachable(node, byId, memo)) reachable.Add(node);
        }
        return reachable;
    }

    private static bool IsReachable(FileNode node, Dictionary<Guid, FileNode> byId, Dictionary<Guid, bool> memo)
    {
        if (memo.TryGetValue(node.Id, out var cached)) return cached;
        var visited = new HashSet<Guid>();
        var current = node;
        for (var depth = 0; depth < 64; depth++)
        {
            if (!visited.Add(current.Id))
            {
                memo[node.Id] = false;
                return false;
            }
            if (current.ParentId is null)
            {
                foreach (var id in visited) memo[id] = true;
                return true;
            }
            if (!byId.TryGetValue(current.ParentId.Value, out var parent))
            {
                foreach (var id in visited) memo[id] = false;
                return false;
            }
            if (memo.TryGetValue(parent.Id, out var parentReachable))
            {
                foreach (var id in visited) memo[id] = parentReachable;
                return parentReachable;
            }
            current = parent;
        }
        memo[node.Id] = false;
        return false;
    }

    private sealed record ManifestProjection(
        Guid FileNodeId,
        Guid TargetRevisionId,
        Guid? IndexedRevisionId,
        Guid? GeneratedRevisionId,
        string? PolicyVersion,
        FileIndexState State,
        DateTimeOffset? SecurityScannedAt,
        string SecurityRiskLevel,
        string? LastErrorCode,
        string? Summary,
        string[] Tags)
    {
        public bool HasSafeMetadata(Guid currentRevision) =>
            IndexMetadata.IsSafeFileMetadata(TargetRevisionId, currentRevision, IndexedRevisionId,
                GeneratedRevisionId, PolicyVersion, State, SecurityScannedAt, SecurityRiskLevel, LastErrorCode);
    }
}
