using System.Security.Claims;
using Cairn.Server.Data;
using Cairn.Server.Sites;
using Cairn.Server.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Files;

[ApiController]
[Authorize]
[Route("v1/workspaces/{workspaceId:guid}/files/nodes/{nodeId:guid}/shares")]
public sealed class FileSharesController(CairnDbContext db, FileTreeService tree,
    IImmutableBlobStore blobs, TimeProvider clock) : ControllerBase
{
    private Guid UserId => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    [HttpGet("/v1/shares")]
    public async Task<IActionResult> ListAll(CancellationToken ct)
    {
        var links = await (
            from workspace in WorkspaceAccessService.OwnedBy(db, UserId)
            join link in db.FileShareLinks.AsNoTracking() on workspace.Id equals link.WorkspaceId
            join node in db.FileNodes.AsNoTracking() on link.FileNodeId equals node.Id
            orderby link.CreatedAt descending
            select new { Link = link, WorkspaceName = workspace.Name, IsRoot = node.ParentId == null }
        ).ToListAsync(ct);
        return Ok(links.Select(row => View(row.Link, row.WorkspaceName,
            row.IsRoot ? "workspace" : row.Link.IncludeSubpages ? "subtree" : "page")));
    }

    [HttpPut("/v1/shares/{linkId:guid}/state"), Cairn.Server.Identity.BrowserAntiforgery]
    public async Task<IActionResult> SetGlobalState(Guid linkId, StateRequest request, CancellationToken ct)
    {
        var link = await db.FileShareLinks.AsNoTracking().SingleOrDefaultAsync(item => item.Id == linkId, ct);
        return link is null ? NotFound() : await SetState(link.WorkspaceId, link.FileNodeId, linkId, request, ct);
    }

    [HttpGet("/v1/workspaces/{workspaceId:guid}/shares"), Cairn.Server.Hosting.RequiresWriteLease]
    public async Task<IActionResult> ListWorkspace(Guid workspaceId, CancellationToken ct)
    {
        if (!await WorkspaceAccessService.ReadableBy(db, UserId).AnyAsync(item => item.Id == workspaceId, ct))
            return NotFound();
        var root = await tree.EnsureRootAsync(workspaceId, ct);
        return await List(workspaceId, root.Id, ct);
    }

    [HttpPost("/v1/workspaces/{workspaceId:guid}/shares"), Cairn.Server.Identity.BrowserAntiforgery]
    public async Task<IActionResult> CreateWorkspace(Guid workspaceId, CreateRequest request, CancellationToken ct)
    {
        if (!await WorkspaceAccessService.ReadableBy(db, UserId).AnyAsync(item => item.Id == workspaceId, ct))
            return NotFound();
        var root = await tree.EnsureRootAsync(workspaceId, ct);
        return await Create(workspaceId, root.Id, request with { IncludeSubpages = true }, ct);
    }

    [HttpGet]
    public async Task<IActionResult> List(Guid workspaceId, Guid nodeId, CancellationToken cancellationToken)
    {
        if (!await CanManage(workspaceId, nodeId, cancellationToken)) return NotFound();
        var links = await db.FileShareLinks.AsNoTracking()
            .Where(link => link.WorkspaceId == workspaceId && link.FileNodeId == nodeId)
            .OrderByDescending(link => link.CreatedAt).ToListAsync(cancellationToken);
        return Ok(links.Select(link => View(link)));
    }

    [HttpPost]
    [Cairn.Server.Identity.BrowserAntiforgery]
    public async Task<IActionResult> Create(Guid workspaceId, Guid nodeId, [FromBody] CreateRequest request,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await ShareAssetScope.OrderWithPrivateWritesAsync(db, workspaceId, UserId, cancellationToken);
        if (!await CanManage(workspaceId, nodeId, cancellationToken)) return NotFound();
        if (request.AccessCode is { Length: > 0 and < 6 or > 64 }
            || request.DurationHours is < 1 or > 720) return BadRequest();
        var now = clock.GetUtcNow();
        var targetNode = await db.FileNodes.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == nodeId && item.WorkspaceId == workspaceId
                && item.DeletedAt == null, cancellationToken);
        if (targetNode is null) return NotFound();
        var includeSubpages = targetNode.ParentId is null || request.IncludeSubpages;
        Guid[] allowedAssets = [];
        if (!includeSubpages)
        {
            if (targetNode.CurrentRevisionId is { } revisionId
                && targetNode.Kind is FileNodeKind.Markdown or FileNodeKind.Html)
            {
                var blobKey = await db.FileRevisions.AsNoTracking()
                    .Where(item => item.Id == revisionId)
                    .Select(item => item.BlobKey)
                    .SingleOrDefaultAsync(cancellationToken);
                if (blobKey is not null)
                    allowedAssets = await ShareAssetScope.ExtractAllowedAssetIdsAsync(
                        db, tree, blobs, targetNode, blobKey, cancellationToken);
            }
        }
        var link = new FileShareLink
        {
            WorkspaceId = workspaceId, FileNodeId = nodeId,
            Slug = SitePublicLinkAccess.NewSlug(),
            CodeHash = SitePublicLinkAccess.HashCode(request.AccessCode),
            IncludeSubpages = includeSubpages,
            AllowedAssetNodeIds = allowedAssets,
            CreatedAt = now,
            ExpiresAt = request.DurationHours is { } hours ? now.AddHours(hours) : null
        };
        db.FileShareLinks.Add(link);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return StatusCode(StatusCodes.Status201Created, View(link));
    }

    [HttpPut("{linkId:guid}/state")]
    [Cairn.Server.Identity.BrowserAntiforgery]
    public async Task<IActionResult> SetState(Guid workspaceId, Guid nodeId, Guid linkId,
        [FromBody] StateRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await ShareAssetScope.OrderWithPrivateWritesAsync(db, workspaceId, UserId, cancellationToken);
        if (!await WorkspaceAccessService.OwnedBy(db, UserId)
                .AnyAsync(workspace => workspace.Id == workspaceId, cancellationToken)) return NotFound();
        var link = await db.FileShareLinks.SingleOrDefaultAsync(item => item.Id == linkId
            && item.WorkspaceId == workspaceId && item.FileNodeId == nodeId, cancellationToken);
        if (link is null) return NotFound();
        if (link.DisabledAt is not null) return Conflict(new { error = "disabled_link" });
        if (request.State is not ("active" or "paused" or "disabled")) return BadRequest();
        var now = clock.GetUtcNow();
        if (request.State == "active")
        {
            if (!await CanManage(workspaceId, nodeId, cancellationToken)) return NotFound();
            if (link.ExpiresAt is { } expiry && expiry <= now) return Conflict(new { error = "expired_link" });
        }
        link.PausedAt = request.State == "paused" ? now : null;
        if (request.State == "disabled") link.DisabledAt = now;
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Ok(View(link));
    }

    private async Task<bool> CanManage(Guid workspaceId, Guid nodeId, CancellationToken cancellationToken) =>
        await WorkspaceAccessService.ReadableBy(db, UserId)
            .AnyAsync(workspace => workspace.Id == workspaceId, cancellationToken)
        && await tree.IsActiveNodeAsync(workspaceId, nodeId, cancellationToken);

    private static object View(FileShareLink link, string? workspaceName = null, string? scope = null) => new
    {
        link.Id, link.WorkspaceId, link.FileNodeId, link.CreatedAt, link.ExpiresAt, link.PausedAt, link.DisabledAt,
        link.IncludeSubpages, workspaceName, scope, requiresCode = link.CodeHash is not null,
        url = $"/share/{link.Slug}"
    };

    public sealed record CreateRequest(string? AccessCode, int? DurationHours, bool IncludeSubpages);
    public sealed record StateRequest(string State);
}
