namespace Cairn.Server.Tasks;

public sealed class ProjectTask
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }
    public Guid? RequirementId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string DescriptionFormat { get; set; } = "markdown";
    public Guid? AssigneeId { get; set; }
    public DateOnly? PlannedStartDate { get; set; }
    public DateOnly? DueDate { get; set; }
    public DateOnly? ScheduleStart { get; private set; }
    public DateOnly? ScheduleEnd { get; private set; }
    public string Status { get; set; } = "todo";
    public string StatusCategory { get; set; } = "todo";
    public Guid CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Version { get; set; } = 1;
    public DateTimeOffset? ClosedAt { get; set; }
    public Guid? ClosedBy { get; set; }
    public string? ClosedChannel { get; set; }
    public string? CancelReason { get; set; }
    public string? CancelReasonFormat { get; set; }
    public long ReopenedVersion { get; set; }
    public decimal? EstimatedPoints { get; set; }
    public decimal SpentPoints { get; set; }
}

public sealed class ProjectTaskEvent
{
    public Guid TaskId { get; set; }
    public long Version { get; set; }
    public Guid ProjectId { get; set; }
    public Guid ActorId { get; set; }
    public string Channel { get; set; } = string.Empty;
    public string? ClientId { get; set; }
    public DateTimeOffset At { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string? Note { get; set; }
    public string NoteFormat { get; set; } = "markdown";
    public string? NotePlainSummary { get; set; }
    public decimal? PointsDelta { get; set; }
    public string Changes { get; set; } = "{}";
    public Guid ClientRequestId { get; set; }
    public string IntentHash { get; set; } = string.Empty;
    public short FirstStatusCode { get; set; }
}

public sealed class TaskTag
{
    public Guid TaskId { get; set; }
    public string TagKey { get; set; } = string.Empty;
    public Guid ProjectId { get; set; }
    public string Tag { get; set; } = string.Empty;
    public short SortOrder { get; set; }
}

public sealed class TaskAttachment
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }
    public Guid? TaskId { get; set; }
    public Guid? RequirementId { get; set; }
    public long? EventVersion { get; set; }
    public string ScopeKind { get; set; } = "staged";
    public string FileName { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public string PreviewKind { get; set; } = "none";
    public long SizeBytes { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public string BlobKey { get; set; } = string.Empty;
    public Guid UploadedBy { get; set; }
    public DateTimeOffset UploadedAt { get; set; }
    public long? AddedVersion { get; set; }
    public long? RemovedVersion { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
}

public sealed class TaskReference
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }
    public Guid TaskId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string IdentityKey { get; set; } = string.Empty;
    public long AddedVersion { get; set; }
    public long? RemovedVersion { get; set; }
    public Guid? WorkspaceId { get; set; }
    public Guid? NodeId { get; set; }
    public string? RepositoryUrl { get; set; }
    public string? CommitSha { get; set; }
    public string? RepoPath { get; set; }
    public int? LineStart { get; set; }
    public int? LineEnd { get; set; }
    public string? Permalink { get; set; }
    public Guid? ReleaseId { get; set; }
    public Guid? ResultId { get; set; }
}
