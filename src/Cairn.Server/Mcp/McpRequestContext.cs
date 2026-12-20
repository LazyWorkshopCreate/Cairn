using System.Globalization;
using System.Security.Claims;
using Cairn.Server.Data;
using Cairn.Server.Files;
using Cairn.Server.Identity;
using Cairn.Server.Projects;
using Cairn.Server.Sites;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;

namespace Cairn.Server.Mcp;

public sealed class McpRequestContext(
    IHttpContextAccessor httpContextAccessor,
    CairnDbContext db,
    WorkspaceAccessService access,
    SiteAccessService sites,
    ProjectAccessService projects,
    FileTreeService tree)
{
    public HttpContext HttpContext =>
        httpContextAccessor.HttpContext
        ?? throw new InvalidOperationException("HTTP context is unavailable for the MCP request.");

    public ClaimsPrincipal User => HttpContext.User;
    internal void RecordAuditResult(string type, Guid? resourceId, Guid? workspaceId = null, int? count = null,
        string? reason = null, string? visitorHint = null) =>
        HttpContext.Features.Set(new McpReadObservation(type, resourceId, workspaceId, count, reason));

    public Guid RequireAuthorizationSubject() =>
        Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var actor)
            ? actor : throw McpToolException.Forbidden();

    public RequestSourceAttribution Source => RequestSourceAttribution.FromPrincipal(User);
    public string ClientId => TruncateClientId(User.FindFirstValue("client_id")) ?? "cairn-mcp";
    public IReadOnlyList<string> Scopes => User.GetScopes().ToArray();

    public void RequireWriteScope()
    {
        if (!User.HasScope(McpAuthConstants.WriteScope))
            throw McpToolException.InsufficientScope(McpAuthConstants.WriteScope);
    }

    internal IQueryable<Workspace> EffectiveReadableWorkspaces() => WorkspaceAccessService.ReadableBy(db, RequireAuthorizationSubject());
    internal IQueryable<Site> EffectiveReadableSites() => SiteAccessService.ReadableBy(db, RequireAuthorizationSubject());
    internal Task<(Workspace? Workspace, WorkspaceRole Role)> ResolveWorkspaceAsync(Guid id, CancellationToken ct) =>
        access.ResolveAsync(id, RequireAuthorizationSubject(), ct);
    internal Task<(Site? Site, WorkspaceRole Role)> ResolveSiteAsync(Guid id, CancellationToken ct,
        bool includePublic = false) => sites.ResolveAsync(id, RequireAuthorizationSubject(), ct, includePublic);
    internal Task<WorkspaceRole> RecheckSiteWriteRoleAsync(Site locked, CancellationToken ct) =>
        sites.RecheckWriteRoleAsync(locked, RequireAuthorizationSubject(), ct);

    public async Task<(Workspace Workspace, WorkspaceRole Role)> RequireEffectiveWorkspaceAccessAsync(
        Guid workspaceId, WorkspaceRole minimum, CancellationToken ct)
    {
        if (minimum >= WorkspaceRole.ReadWrite) RequireWriteScope();
        var (workspace, role) = await ResolveWorkspaceAsync(workspaceId, ct);
        if (workspace is null || role < minimum) throw McpToolException.NotFound();
        return (workspace, role);
    }

    internal async Task RequireResourceRuleAccessAsync(string kind, Guid resource, bool write, CancellationToken ct)
    {
        if (write) RequireWriteScope();
        if (!await CanEditResourceRuleAsync(kind, resource, ct)) throw McpToolException.NotFound();
    }

    internal Task<bool> CanEditResourceRuleAsync(string kind, Guid id, CancellationToken ct) => kind switch
    {
        "workspace" => EffectiveReadableWorkspaces().AnyAsync(item => item.Id == id, ct),
        "project" => projects.ProjectsFor(RequireAuthorizationSubject()).AnyAsync(item => item.Id == id, ct),
        "site" => EffectiveReadableSites().AnyAsync(item => item.Id == id, ct),
        _ => Task.FromResult(false)
    };

    public async Task<(Workspace Workspace, WorkspaceRole Role, FileNode Node, string Path)> RequireActiveNodeAsync(
        Guid workspaceId,
        Guid? nodeId,
        string? path,
        WorkspaceRole minRole,
        bool allowFolder,
        CancellationToken cancellationToken)
    {
        var (workspace, role) = await RequireEffectiveWorkspaceAccessAsync(workspaceId, minRole, cancellationToken);
        var normalizedPath = NormalizeOptionalPath(path);
        if (nodeId is null && normalizedPath is null)
        {
            throw McpToolException.Validation("Specify either 'nodeId' or 'path'.");
        }

        FileNode? node = null;
        string[]? resolvedSegments = null;
        if (normalizedPath is not null)
        {
            var segments = FilePath.Parse(normalizedPath);
            if (segments is null)
            {
                throw McpToolException.Validation("Invalid relative file path.", "Use forward slashes without leading '/', '..', or '%' characters.");
            }
            node = await tree.ResolveAsync(workspaceId, segments, cancellationToken);
            if (nodeId is Guid requestedId && node is not null && node.Id != requestedId)
            {
                throw McpToolException.Validation("Supplied 'nodeId' and 'path' refer to different nodes.");
            }
            resolvedSegments = segments;
        }
        else if (nodeId is Guid id)
        {
            node = await db.FileNodes.AsNoTracking()
                .SingleOrDefaultAsync(item => item.Id == id && item.WorkspaceId == workspaceId && item.DeletedAt == null, cancellationToken);
            if (node is not null && !await tree.IsActiveNodeAsync(workspaceId, node.Id, cancellationToken))
            {
                node = null;
            }
        }

        if (node is null || node.ParentId is null)
        {
            throw McpToolException.NotFound("File or folder node not found in this workspace.");
        }

        if (!allowFolder && node.Kind == FileNodeKind.Folder)
        {
            throw McpToolException.Validation("Operation applies to files only, not folders.", "Pass a document or asset nodeId/path, or use 'tree_get'.");
        }

        var displayPath = resolvedSegments is not null
            ? string.Join('/', resolvedSegments)
            : await ResolveActivePathAsync(workspaceId, node, cancellationToken);

        RecordAuditResult(node.Kind == FileNodeKind.Folder ? "folder" : "document", node.Id, workspaceId, 1);
        return (workspace, role, node, displayPath);
    }

    public async Task<string> ResolveActivePathAsync(Guid workspaceId, FileNode node, CancellationToken cancellationToken)
    {
        var segments = await ShareAssetScope.ResolveActivePathAsync(db, workspaceId, node, cancellationToken);
        return segments is null ? node.Name : string.Join('/', segments);
    }

    public static Guid ParseRevisionMatch(string? ifMatch, Guid? currentRevisionId, string? hint = null)
    {
        if (string.IsNullOrWhiteSpace(ifMatch))
        {
            throw McpToolException.PreconditionRequired(
                "Current 'ifMatch' revision ID is required before overwriting.",
                currentRevisionId: currentRevisionId,
                hint: hint ?? "Call 'file_get' first and pass its 'revisionId' as 'ifMatch'.");
        }

        var trimmed = TrimQuotes(ifMatch);
        if (!Guid.TryParse(trimmed, out var expectedRevisionId))
        {
            throw McpToolException.Validation("Invalid 'ifMatch' revision identifier format.", "Pass the exact 'revisionId' GUID from 'file_get'.");
        }

        if (currentRevisionId is Guid actual && actual != expectedRevisionId)
        {
            throw McpToolException.RevisionConflict(
                "Document changed since your last read.",
                currentRevisionId: actual,
                hint: "Re-read the document via 'file_get' and retry with the new 'revisionId'.");
        }

        return expectedRevisionId;
    }

    public static long ParseVersionMatch(string? ifMatch, char expectedPrefix, long currentVersion, string resourceLabel)
    {
        if (string.IsNullOrWhiteSpace(ifMatch))
        {
            throw McpToolException.PreconditionRequired(
                $"Current 'ifMatch' version tag is required for {resourceLabel}.",
                currentVersion: currentVersion,
                hint: $"Pass \"{expectedPrefix}{currentVersion}\" or \"{currentVersion}\" as 'ifMatch'.");
        }

        var trimmed = TrimQuotes(ifMatch);
        if (trimmed.Length > 1 && char.ToLowerInvariant(trimmed[0]) == char.ToLowerInvariant(expectedPrefix))
        {
            trimmed = trimmed[1..];
        }

        if (!long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed < 0)
        {
            throw McpToolException.Validation($"Invalid 'ifMatch' version tag '{ifMatch}' for {resourceLabel}.");
        }

        if (parsed != currentVersion)
        {
            throw McpToolException.RevisionConflict(
                $"{resourceLabel} version mismatch.",
                currentVersion: currentVersion,
                hint: $"Refresh the {resourceLabel} version and pass \"{expectedPrefix}{currentVersion}\".");
        }

        return parsed;
    }

    public static string? NormalizeOptionalPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        return path.Trim().Trim('/');
    }

    public static string TrimQuotes(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
        {
            trimmed = trimmed[1..^1];
        }
        return trimmed;
    }

    public static string? TruncateClientId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        var trimmed = value.Trim();
        return trimmed.Length <= 256 ? trimmed : trimmed[..256];
    }
}

internal sealed record McpReadObservation(string? Type, Guid? ResourceId, Guid? WorkspaceId, int? Count, string? Reason = null,
    Guid? CoverageId = null);
