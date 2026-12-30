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
            select new { Link = link, WorkspaceName = workspace.Name, NodeName = node.Name, IsRoot = node.ParentId == null }
        ).ToListAsync(ct);
        return Ok(links.Select(row => View(row.Link, row.WorkspaceName,
            row.IsRoot ? "workspace" : row.Link.IncludeSubpages ? "subtree" : "page",
            row.IsRoot ? string.Empty : row.NodeName)));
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
        var targetNode = await db.FileNodes.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == nodeId && item.WorkspaceId == workspaceId, cancellationToken);
        if (targetNode is null) return NotFound();
        var links = await db.FileShareLinks.AsNoTracking()
            .Where(link => link.WorkspaceId == workspaceId && link.FileNodeId == nodeId)
            .OrderByDescending(link => link.CreatedAt).ToListAsync(cancellationToken);
        var isRoot = targetNode.ParentId is null;
        return Ok(links.Select(link => View(link, null,
            isRoot ? "workspace" : link.IncludeSubpages ? "subtree" : "page",
            isRoot ? string.Empty : targetNode.Name)));
    }

    [HttpPost]
    [Cairn.Server.Identity.BrowserAntiforgery]
    public async Task<IActionResult> Create(Guid workspaceId, Guid nodeId, [FromBody] CreateRequest request,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await ShareAssetScope.OrderWithPrivateWritesAsync(db, workspaceId, UserId, cancellationToken);
        if (!await CanManage(workspaceId, nodeId, cancellationToken)) return NotFound();
        if (!TryNormalizeLabel(request.Label, out var label))
            return BadRequest(new { error = "invalid_label" });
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
            Label = label,
            CodeVersion = 1,
            UpdatedAt = null,
            IncludeSubpages = includeSubpages,
            AllowedAssetNodeIds = allowedAssets,
            CreatedAt = now,
            ExpiresAt = request.DurationHours is { } hours ? now.AddHours(hours) : null
        };
        db.FileShareLinks.Add(link);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        var workspaceName = await db.Workspaces.AsNoTracking().Where(workspace => workspace.Id == workspaceId)
            .Select(workspace => workspace.Name).SingleOrDefaultAsync(cancellationToken);
        var isRoot = targetNode.ParentId is null;
        return StatusCode(StatusCodes.Status201Created, View(link, workspaceName,
            isRoot ? "workspace" : includeSubpages ? "subtree" : "page",
            isRoot ? string.Empty : targetNode.Name));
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
        var workspaceName = await db.Workspaces.AsNoTracking().Where(workspace => workspace.Id == workspaceId)
            .Select(workspace => workspace.Name).SingleOrDefaultAsync(cancellationToken);
        var targetNode = await db.FileNodes.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == nodeId && item.WorkspaceId == workspaceId, cancellationToken);
        var isRoot = targetNode?.ParentId is null;
        return Ok(View(link, workspaceName,
            isRoot ? "workspace" : link.IncludeSubpages ? "subtree" : "page",
            isRoot ? string.Empty : targetNode?.Name ?? string.Empty));
    }

    [HttpPatch("/v1/shares/{linkId:guid}")]
    [Cairn.Server.Identity.BrowserAntiforgery]
    public async Task<IActionResult> UpdateGlobal(Guid linkId, [FromBody] UpdateShareRequest request,
        CancellationToken cancellationToken)
    {
        var link = await db.FileShareLinks.AsNoTracking().SingleOrDefaultAsync(item => item.Id == linkId, cancellationToken);
        return link is null ? NotFound()
            : await UpdateScoped(link.WorkspaceId, link.FileNodeId, linkId, request, cancellationToken);
    }

    [HttpPatch("{linkId:guid}")]
    [Cairn.Server.Identity.BrowserAntiforgery]
    public Task<IActionResult> UpdateScoped(Guid workspaceId, Guid nodeId, Guid linkId,
        [FromBody] UpdateShareRequest request, CancellationToken cancellationToken) =>
        UpdateCore(workspaceId, nodeId, linkId, request, cancellationToken);

    private async Task<IActionResult> UpdateCore(Guid workspaceId, Guid nodeId, Guid linkId,
        UpdateShareRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await ShareAssetScope.OrderWithPrivateWritesAsync(db, workspaceId, UserId, cancellationToken);
        if (!await WorkspaceAccessService.OwnedBy(db, UserId)
                .AnyAsync(workspace => workspace.Id == workspaceId, cancellationToken)) return NotFound();
        var link = await db.FileShareLinks.SingleOrDefaultAsync(item => item.Id == linkId
            && item.WorkspaceId == workspaceId && item.FileNodeId == nodeId, cancellationToken);
        if (link is null) return NotFound();
        if (link.DisabledAt is not null) return Conflict(new { error = "disabled_link" });
        var now = clock.GetUtcNow();

        if (request.Label is not null)
        {
            if (!TryNormalizeLabel(request.Label, out var label))
                return BadRequest(new { error = "invalid_label" });
            link.Label = label;
        }

        var expiryMode = request.ExpiryMode ?? "keep";
        if (expiryMode is not ("keep" or "set_duration" or "never"))
            return BadRequest(new { error = "invalid_expiry_mode" });
        switch (expiryMode)
        {
            case "keep":
                if (request.DurationHours is not null)
                    return BadRequest(new { error = "invalid_duration" });
                break;
            case "never":
                if (request.DurationHours is not null)
                    return BadRequest(new { error = "invalid_duration" });
                link.ExpiresAt = null;
                break;
            case "set_duration":
                if (request.DurationHours is not (>= 1 and <= 720))
                    return BadRequest(new { error = "invalid_duration" });
                link.ExpiresAt = now.AddHours(request.DurationHours.Value);
                break;
        }

        var accessCodeMode = request.AccessCodeMode ?? "keep";
        if (accessCodeMode is not ("keep" or "set" or "clear"))
            return BadRequest(new { error = "invalid_access_code_mode" });
        switch (accessCodeMode)
        {
            case "keep":
                if (request.AccessCode is not null and not "")
                    return BadRequest(new { error = "invalid_access_code" });
                break;
            case "set":
                if (request.AccessCode is not { Length: >= 6 and <= 64 })
                    return BadRequest(new { error = "invalid_access_code" });
                link.CodeHash = SitePublicLinkAccess.HashCode(request.AccessCode);
                link.CodeVersion += 1;
                break;
            case "clear":
                if (request.AccessCode is not null and not "")
                    return BadRequest(new { error = "invalid_access_code" });
                link.CodeHash = null;
                link.CodeVersion += 1;
                break;
        }

        link.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        var targetNode = await db.FileNodes.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == nodeId && item.WorkspaceId == workspaceId, cancellationToken);
        var workspaceName = await db.Workspaces.AsNoTracking().Where(workspace => workspace.Id == workspaceId)
            .Select(workspace => workspace.Name).SingleOrDefaultAsync(cancellationToken);
        var isRoot = targetNode?.ParentId is null;
        return Ok(View(link, workspaceName,
            isRoot ? "workspace" : link.IncludeSubpages ? "subtree" : "page",
            isRoot ? string.Empty : targetNode?.Name));
    }

    private async Task<bool> CanManage(Guid workspaceId, Guid nodeId, CancellationToken cancellationToken) =>
        await WorkspaceAccessService.ReadableBy(db, UserId)
            .AnyAsync(workspace => workspace.Id == workspaceId, cancellationToken)
        && await tree.IsActiveNodeAsync(workspaceId, nodeId, cancellationToken);

    private static bool TryNormalizeLabel(string? raw, out string normalized)
    {
        if (raw is null)
        {
            normalized = string.Empty;
            return true;
        }
        var trimmed = raw.Trim();
        if (trimmed.Length > 80 || trimmed.Any(char.IsControl))
        {
            normalized = string.Empty;
            return false;
        }
        normalized = trimmed;
        return true;
    }

    private static object View(FileShareLink link, string? workspaceName = null, string? scope = null,
        string? nodeName = null) => new
    {
        link.Id, link.WorkspaceId, link.FileNodeId, link.CreatedAt, link.ExpiresAt, link.PausedAt, link.DisabledAt,
        link.IncludeSubpages, workspaceName, scope, requiresCode = link.CodeHash is not null,
        url = $"/share/{link.Slug}", link.Label, link.CodeVersion, link.UpdatedAt, nodeName
    };

    public sealed record CreateRequest(string? AccessCode, int? DurationHours, bool IncludeSubpages, string? Label = null);
    public sealed record UpdateShareRequest(string? Label, string? ExpiryMode, int? DurationHours,
        string? AccessCodeMode, string? AccessCode);
    public sealed record StateRequest(string State);
}
