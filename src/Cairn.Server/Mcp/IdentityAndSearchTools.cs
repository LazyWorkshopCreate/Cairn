using System.ComponentModel;
using Cairn.Server.Data;
using Cairn.Server.Indexing;
using Cairn.Server.Identity;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Server;

namespace Cairn.Server.Mcp;

[McpServerToolType]
public sealed class IdentityAndSearchTools(CairnDbContext db, McpRequestContext ctx)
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
    [Description("Full-text and metadata search of accessible workspaces, documents, assets, and sites (max 50 hits)." + CairnAccessPolicy.ReadHint)]
    public async Task<SearchResultPayload> Search(
        [Description("Keyword query matched against titles, descriptions, tags, extracted text, and AI summaries (max 100 chars).")]
        string? query = null,
        [Description("Filter by an exact human or generated tag (max 40 chars).")]
        string? tag = null,
        [Description("Optional hit type filter: workspace, markdown, html, image, asset, or site.")]
        string? type = null,
        CancellationToken cancellationToken = default)
    {
        var q = string.IsNullOrWhiteSpace(query) ? null : query.Trim();
        var cleanTag = string.IsNullOrWhiteSpace(tag) ? null : tag.Trim();
        if (string.IsNullOrEmpty(q) && string.IsNullOrEmpty(cleanTag))
        {
            throw McpToolException.Validation("Specify 'query', 'tag', or both.");
        }
        if (q?.Length > 100 || cleanTag?.Length > 40)
        {
            throw McpToolException.Validation("Query must be <= 100 chars and tag <= 40 chars.");
        }
        if (type is not (null or "workspace" or "markdown" or "html" or "image" or "asset" or "site"))
        {
            throw McpToolException.Validation("Invalid 'type'. Expected workspace, markdown, html, image, asset, or site.");
        }

        var result = await CairnSearch.SearchAsync(db, ctx.RequireAuthorizationSubject(), q, cleanTag, type, cancellationToken);
        ctx.RecordAuditResult("search", null, count: result.TotalReturned);
        return result;
    }

    public sealed record WhoAmIResult(
        Guid UserId,
        string DisplayName,
        Guid? DefaultWorkspaceId,
        string ClientId,
        IReadOnlyList<string> Scopes);
}
