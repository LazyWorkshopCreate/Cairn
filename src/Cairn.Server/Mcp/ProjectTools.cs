using System.ComponentModel;
using Cairn.Server.Projects;
using Cairn.Server.Workspaces;
using ModelContextProtocol.Server;

namespace Cairn.Server.Mcp;

[McpServerToolType]
public sealed class ProjectTools(ProjectService projects, McpRequestContext ctx)
{
    [McpServerTool(Name = "project_tree", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Discover the owner’s project tree and parent relationships and effective linked resources. Nodes beneath hidden ancestors return metadataVersion 0 and an empty etag in tree; read project_get before guarded updates.")]
    public async Task<object> ProjectTree(CancellationToken ct = default)
    {
        var result = await projects.TreeAsync(ctx.Source, ct, browserSession: false, includeAgentInstructions: true);
        ctx.RecordAuditResult("project", null, count: result.Nodes.Count(n => n.MyRole > WorkspaceRole.None));
        return result;
    }

    [McpServerTool(Name = "project_get", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read a project and its current ifMatch. Includes resource links and Agent rules.")]
    public async Task<object> ProjectGet(
        Guid projectId,
        CancellationToken ct = default)
    {
        var project = await projects.GetAsync(ctx.Source, projectId, ct, browserSession: false, includeAgentInstructions: true);
        if (project.AgentInstructions is { } rule)
            project = project with { AgentInstructions = rule with { IfMatch = rule.Etag } };
        ctx.RecordAuditResult("project", projectId, count: 1);
        var result = TrackingToolJson.WithMatch(project);
        return result;
    }

    [McpServerTool(Name = "project_create", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Create a project. Optionally link workspaces and sites.")]
    public async Task<object> ProjectCreate(
        Guid clientRequestId,
        string name,
        Guid? parentId = null,
        string? description = null,
        Guid[]? workspaceIds = null,
        Guid[]? siteIds = null,
        CancellationToken ct = default) =>
        await projects.CreateAsync(ctx.Source, new(clientRequestId, parentId, name, description,
            workspaceIds, siteIds), ct);

    [McpServerTool(Name = "project_update", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Edit project metadata, transfer ownership or update its direct resource links using the observed ifMatch.")]
    public async Task<object> ProjectUpdate(
        Guid projectId,
        string ifMatch,
        Guid clientRequestId,
        string? name = null,
        string? description = null,
        Guid[]? addWorkspaceIds = null,
        Guid[]? removeWorkspaceIds = null,
        Guid[]? addSiteIds = null,
        Guid[]? removeSiteIds = null,
        CancellationToken ct = default) =>
        await projects.UpdateAsync(ctx.Source, projectId, ifMatch, new(clientRequestId, name, description,
            addWorkspaceIds, removeWorkspaceIds, addSiteIds, removeSiteIds), ct);

    [McpServerTool(Name = "project_archive", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("Permanently archive an empty project using its current ifMatch.")]
    public async Task<object> ProjectArchive(
        Guid projectId,
        string ifMatch,
        Guid clientRequestId,
        CancellationToken ct = default) =>
        await projects.ArchiveAsync(ctx.Source, projectId, ifMatch, new(clientRequestId), ct);

    [McpServerTool(Name = "project_from_document_targets", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("List writable task projects, prioritizing those linked to the supplied shared workspace.")]
    public async Task<object> ProjectFromDocumentTargets(
        Guid? workspaceId = null,
        CancellationToken ct = default) =>
        await projects.DocumentTargetsAsync(ctx.Source, workspaceId, ct);
}
