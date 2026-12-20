using Cairn.Server.Workspaces;

namespace Cairn.Server.Projects;

public sealed class Project
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? ParentId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string NormalizedName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public Guid OwnerUserId { get; set; }
    public Guid CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long MetadataVersion { get; set; } = 1;
    public DateTimeOffset? ArchivedAt { get; set; }
}

public sealed class ProjectClosure
{
    public Guid AncestorId { get; set; }
    public Guid DescendantId { get; set; }
    public int Depth { get; set; }
}

public sealed class ProjectWorkspace
{
    public Guid ProjectId { get; set; }
    public Guid WorkspaceId { get; set; }
}

public sealed class ProjectSite
{
    public Guid ProjectId { get; set; }
    public Guid SiteId { get; set; }
}

public sealed class ProjectCommandReceipt
{
    public Guid ActorId { get; set; }
    public Guid ClientRequestId { get; set; }
    public string Operation { get; set; } = string.Empty;
    public Guid TargetId { get; set; }
    public Guid ProjectId { get; set; }
    public string IntentHash { get; set; } = string.Empty;
    public short FirstStatusCode { get; set; }
    public long AppliedMetadataVersion { get; set; }
}
