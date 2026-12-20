using System.ComponentModel;
using System.Text.Json.Serialization;
using Cairn.Server.AgentInstructions;
using Cairn.Server.Data;
using Cairn.Server.Files;
using Cairn.Server.Identity;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Server;

namespace Cairn.Server.Mcp;

[McpServerToolType]
public sealed class WorkspaceTools(
    CairnDbContext db,
    PersonalWorkspaceService workspaces,
    ResourceAgentInstructionService instructions,
    McpRequestContext ctx)
{
    [McpServerTool(Name = "workspace_list", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("List active workspaces owned by the authenticated owner.")]
    public async Task<IReadOnlyList<WorkspaceSummaryDto>> List(CancellationToken cancellationToken)
    {
        var userId = ctx.RequireAuthorizationSubject();
        var candidates = await ctx.EffectiveReadableWorkspaces()
            .OrderBy(item => item.Name)
            .Select(item => item.Id)
            .ToListAsync(cancellationToken);

        var result = new List<WorkspaceSummaryDto>();
        foreach (var workspaceId in candidates)
        {
            var (workspace, role) = await ctx.ResolveWorkspaceAsync(workspaceId, cancellationToken);
            if (workspace is not null && role >= WorkspaceRole.ReadOnly)
            {
                result.Add(ToSummary(workspace, role));
            }
        }
        var summaries = await instructions.SummariesAsync(AgentResourceKind.Workspace,
            result.Select(item => item.WorkspaceId).ToArray(), userId, browser: false, cancellationToken);
        ctx.RecordAuditResult("workspace", null, count: result.Count);
        return result.Select(item => item with
        {
            HasAgentInstructions = summaries.GetValueOrDefault(item.WorkspaceId)?.HasContent == true,
            AgentInstructionsUpdatedAt = summaries.GetValueOrDefault(item.WorkspaceId)?.UpdatedAt
        }).ToArray();
    }

    [McpServerTool(Name = "workspace_get", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Get workspace details, Agent instructions, and the metadataVersion ifMatch token.")]
    public async Task<WorkspaceDetailDto> Get(
        [Description("Workspace GUID.")] Guid workspaceId,
        CancellationToken cancellationToken)
    {
        var (workspace, role) = await ctx.RequireEffectiveWorkspaceAccessAsync(workspaceId, WorkspaceRole.ReadOnly, cancellationToken);
        var rule = await instructions.GetVisibleAsync(AgentResourceKind.Workspace, workspaceId, ctx.RequireAuthorizationSubject(),
            browser: false, cancellationToken);
        ctx.RecordAuditResult("workspace", workspaceId, workspaceId, 1);
        return new WorkspaceDetailDto(
            workspace.Id,
            workspace.Name,
            workspace.Description,
            workspace.Tags,
            workspace.MetadataVersion,
            $"m{workspace.MetadataVersion}",
            FormatRole(role))
        {

            HasAgentInstructions = rule?.HasContent == true,
            AgentInstructions = rule is null ? null : rule with { IfMatch = rule.Etag }
        };
    }

    [McpServerTool(Name = "workspace_create", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Create a private workspace owned by the authenticated owner.")]
    public async Task<WorkspaceSummaryDto> Create(
        [Description("Workspace name (1-200 characters).")] string name,
        [Description("Optional workspace description.")] string? description = null,
        [Description("Optional array of metadata tags.")] string[]? tags = null,
        CancellationToken cancellationToken = default)
    {
        var cleanName = name.Trim();
        if (cleanName.Length is < 1 or > 200)
        {
            throw McpToolException.Validation("Workspace name must be between 1 and 200 characters.");
        }

        var validatedMetadata = HumanMetadata.Validate(description, tags ?? [])
            ?? throw McpToolException.Validation("Invalid workspace description or tags.");

        var workspace = await workspaces.CreateAsync(ctx.RequireAuthorizationSubject(), cleanName,
            validatedMetadata.Description, validatedMetadata.Tags, cancellationToken);
        return ToSummary(workspace, WorkspaceRole.Owner);
    }

    [McpServerTool(Name = "workspace_update_metadata", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Update workspace name, description, and tags using ifMatch from workspace_get.")]
    public async Task<WorkspaceMetadataUpdatedDto> UpdateMetadata(
        [Description("Workspace GUID.")] Guid workspaceId,
        [Description("Current 'metadataVersionTag' (e.g. 'm0') or integer from 'workspace_get'.")] string ifMatch,
        [Description("Updated workspace name (1-200 chars).")] string name,
        [Description("Updated description.")] string? description = null,
        [Description("Updated tags.")] string[]? tags = null,
        CancellationToken cancellationToken = default)
    {
        var (workspace, _) = await ctx.RequireEffectiveWorkspaceAccessAsync(workspaceId, WorkspaceRole.Admin, cancellationToken);
        var metadata = PersonalWorkspaceService.ValidateMetadata(name, description ?? workspace.Description, tags ?? workspace.Tags)
            ?? throw McpToolException.Validation("Invalid workspace name, description, or tags.");
        var expectedVersion = McpRequestContext.ParseVersionMatch(ifMatch, 'm', workspace.MetadataVersion, "workspace metadata");
        var ownerId = ctx.RequireAuthorizationSubject();
        if (!await workspaces.UpdateMetadataAsync(ownerId, workspaceId, expectedVersion, metadata, cancellationToken))
        {
            var latest = await WorkspaceAccessService.ReadableBy(db, ownerId)
                .Where(item => item.Id == workspaceId)
                .Select(item => (long?)item.MetadataVersion)
                .SingleOrDefaultAsync(cancellationToken);
            throw McpToolException.RevisionConflict("Workspace metadata changed concurrently.", currentVersion: latest);
        }

        var nextVersion = expectedVersion + 1;
        return new WorkspaceMetadataUpdatedDto(
            workspaceId, metadata.Name, metadata.Description, metadata.Tags, nextVersion, $"m{nextVersion}");
    }

    private static string FormatRole(WorkspaceRole role) => role switch
    {
        WorkspaceRole.Owner => "owner",
        WorkspaceRole.Admin => "admin",
        WorkspaceRole.ReadWrite => "readwrite",
        WorkspaceRole.ReadOnly => "readonly",
        _ => "none"
    };

    private static WorkspaceSummaryDto ToSummary(Workspace workspace, WorkspaceRole role) => new(
        workspace.Id,
        workspace.Name,
        workspace.Description,
        workspace.Tags,
        workspace.MetadataVersion,
        $"m{workspace.MetadataVersion}",
        FormatRole(role));

    public sealed record WorkspaceSummaryDto(
        Guid WorkspaceId,
        string Name,
        string Description,
        string[] Tags,
        long MetadataVersion,
        string MetadataVersionTag,
        string Role)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? HasAgentInstructions { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateTimeOffset? AgentInstructionsUpdatedAt { get; init; }
    }

    public sealed record WorkspaceDetailDto(
        Guid WorkspaceId,
        string Name,
        string Description,
        string[] Tags,
        long MetadataVersion,
        string MetadataVersionTag,
        string Role)
    {
        public bool HasAgentInstructions { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public AgentInstructionDocument? AgentInstructions { get; init; }
    }

    public sealed record WorkspaceMetadataUpdatedDto(Guid WorkspaceId, string Name, string Description, string[] Tags, long MetadataVersion, string MetadataVersionTag);
}
