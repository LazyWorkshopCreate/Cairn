using System.Text.Json.Serialization;
using Cairn.Server.AgentInstructions;
using Cairn.Server.Tasks;
using Cairn.Server.Workspaces;

namespace Cairn.Server.Projects;

public sealed record CreateProjectRequest(Guid ClientRequestId, Guid? ParentId, string? Name, string? Description,
    Guid[]? WorkspaceIds, Guid[]? SiteIds);
public sealed record UpdateProjectRequest(Guid ClientRequestId, string? Name, string? Description,
    Guid[]? AddWorkspaceIds, Guid[]? RemoveWorkspaceIds,
    Guid[]? AddSiteIds, Guid[]? RemoveSiteIds);
public sealed record ArchiveProjectRequest(Guid ClientRequestId);
public sealed record ProjectWriteResult(Guid ProjectId, long AppliedMetadataVersion, string Etag,
    string WebUrl, [property: JsonIgnore] int StatusCode);
public sealed record ProjectResource(Guid? Id, string? Name, bool Accessible,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WebUrl)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? HasAgentInstructions { get; init; }
}
public sealed record ProjectView(Guid Id, Guid? ParentId, string Name, string Description, Guid OwnerUserId, string OwnerDisplayName,
    long MetadataVersion, string Etag, WorkspaceRole MyRole, bool CanWrite, bool CanManage,
    ProjectResource[] EffectiveWorkspaces, ProjectResource[] EffectiveSites, string WebUrl,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? OpenTaskCount = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProjectWorkflowSummaryView? Workflow = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? HasAgentInstructions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? HasInheritedAgentInstructions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CanEditAgentInstructions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? AgentInstructionsUpdatedAt { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentInstructionDocument? AgentInstructions { get; init; }
    public bool IsOwner { get; init; }
    public bool CanArchive { get; init; }
    public bool IsNameOnly { get; init; }
    public bool CanCreateChild { get; init; }
}
public sealed record ProjectTreeView(bool CanCreateTopLevel, IReadOnlyList<ProjectView> Nodes, int TotalOpenTaskCount = 0);
public sealed record LinkableResources(IReadOnlyList<ProjectResource> Workspaces, IReadOnlyList<ProjectResource> Sites,
    Guid[] InheritedWorkspaceIds, Guid[] InheritedSiteIds);
public sealed record ProjectTarget(Guid Id, string Name, bool Recommended, string WebUrl);
