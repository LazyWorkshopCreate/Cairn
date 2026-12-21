using System.ComponentModel;
using Cairn.Server.Data;
using Cairn.Server.Identity;
using Cairn.Server.Indexing;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Server;

namespace Cairn.Server.Mcp;

[McpServerToolType]
public sealed class IdentityAndSearchTools(
    CairnDbContext db,
    McpRequestContext ctx,
    UnifiedSearchService search)
{
    [McpServerTool(Name = "whoami", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Return the authenticated user's identity, personal workspace ID, MCP client ID, and granted MCP scopes.")]
    public async Task<WhoAmIResult> WhoAmI(CancellationToken cancellationToken)
    {
        var userId = ctx.RequireAuthorizationSubject();
        var user = await db.Owners.AsNoTracking().SingleOrDefaultAsync(item => item.Id == userId, cancellationToken)
            ?? throw McpToolException.NotFound("Authenticated user record was not found.");
        return new WhoAmIResult(user.Id, LocalOwner.Name, user.DefaultWorkspaceId, ctx.ClientId, ctx.Scopes);
    }

    [McpServerTool(Name = "search", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Unified full-text and metadata search across accessible workspaces, projects, requirements, tasks, documents, assets, and sites (max 50 hits)." + CairnAccessPolicy.ReadHint)]
    public async Task<SearchResultPayload> Search(
        [Description("Keyword query matched against titles, descriptions, tags, task notes, extracted text, page chunks, and AI summaries (max 100 chars).")]
        string? query = null,
        [Description("Filter by an exact human or generated tag (max 40 chars).")]
        string? tag = null,
        [Description("Optional hit type filter: workspace, project, requirement, task, document, markdown, html, image, asset, or site.")]
        string? type = null,
        [Description("Optional pagination cursor returned by a previous search call.")]
        string? cursor = null,
        [Description("Maximum hits to return (1-50, default 50).")]
        int? limit = null,
        [Description("Whether to include plain-text snippets and highlight terms (default true).")]
        bool includeSnippets = true,
        [Description("Optional workspace GUID to scope search to a single workspace.")]
        Guid? workspaceId = null,
        CancellationToken cancellationToken = default)
    {
        var q = string.IsNullOrWhiteSpace(query) ? null : query.Trim();
        var cleanTag = string.IsNullOrWhiteSpace(tag) ? null : tag.Trim();
        var normalizedType = UnifiedSearchService.NormalizeTypeFilter(type);
        if (string.IsNullOrEmpty(q) && string.IsNullOrEmpty(cleanTag))
        {
            throw McpToolException.Validation("Specify 'query', 'tag', or both.");
        }
        if (q?.Length > UnifiedSearchService.MaxQueryLength || cleanTag?.Length > UnifiedSearchService.MaxTagLength)
        {
            throw McpToolException.Validation("Query must be <= 100 chars and tag <= 40 chars.");
        }
        if (!UnifiedSearchService.IsValidTypeFilter(normalizedType))
        {
            throw McpToolException.Validation("Invalid 'type'. Expected workspace, project, requirement, task, document, markdown, html, image, asset, or site.");
        }
        if (workspaceId == Guid.Empty)
        {
            throw McpToolException.Validation("'workspaceId' must not be empty.");
        }
        var effectiveLimit = limit ?? UnifiedSearchService.DefaultLimit;
        if (effectiveLimit is < 1 or > UnifiedSearchService.MaxLimit)
        {
            throw McpToolException.Validation("'limit' must be between 1 and 50.");
        }
        if (!string.IsNullOrWhiteSpace(cursor) && !UnifiedSearchService.TryDecodeCursor(cursor, out _))
        {
            throw McpToolException.Validation("Invalid search cursor.");
        }

        var result = await search.SearchAsync(new UnifiedSearchRequest(
            ActorUserId: ctx.RequireAuthorizationSubject(),
            Query: q,
            Tag: cleanTag,
            Type: normalizedType,
            Cursor: cursor,
            Limit: effectiveLimit,
            IncludeSnippets: includeSnippets,
            WorkspaceId: workspaceId), cancellationToken);
        ctx.RecordAuditResult("search", null, count: result.TotalReturned);
        return result.ToPayload();
    }

    public sealed record WhoAmIResult(
        Guid UserId,
        string DisplayName,
        Guid? DefaultWorkspaceId,
        string ClientId,
        IReadOnlyList<string> Scopes);
}
