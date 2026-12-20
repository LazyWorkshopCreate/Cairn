namespace Cairn.Server.Tasks;

public sealed class ProjectRequirement
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string DescriptionFormat { get; set; } = "markdown";
    public string Status { get; set; } = "draft";
    public string Priority { get; set; } = "medium";
    public DateOnly? TargetDate { get; set; }
    public string TagsJson { get; set; } = "[]";
    public Guid CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    public Guid? ClosedBy { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class RequirementOwner
{
    public Guid RequirementId { get; set; }
    public Guid UserId { get; set; }
}

public sealed class RequirementReference
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }
    public Guid RequirementId { get; set; }
    public Guid WorkspaceId { get; set; }
    public Guid NodeId { get; set; }
    public DateTimeOffset AddedAt { get; set; }
    public Guid AddedBy { get; set; }
}

public sealed class RequirementCommandReceipt
{
    public Guid ActorId { get; set; }
    public Guid ClientRequestId { get; set; }
    public Guid ProjectId { get; set; }
    public Guid RequirementId { get; set; }
    public long AppliedVersion { get; set; }
    public string IntentHash { get; set; } = string.Empty;
    public short FirstStatusCode { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
