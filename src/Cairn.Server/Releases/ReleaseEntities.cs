namespace Cairn.Server.Releases;

public sealed class SoftwareRelease
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }
    public Guid? SiteId { get; set; }
    public string Component { get; set; } = string.Empty;
    public string ComponentKey { get; set; } = string.Empty;
    public string VersionLabel { get; set; } = string.Empty;
    public string VersionKey { get; set; } = string.Empty;
    public long LastEntrySeq { get; set; }
    public DateTimeOffset RegisteredAt { get; set; }
    public Guid RegisteredBy { get; set; }
    public string Channel { get; set; } = string.Empty;
    public string? ClientId { get; set; }
    public DateTimeOffset? VoidedAt { get; set; }
    public Guid? VoidedBy { get; set; }
    public string? VoidReason { get; set; }
}

public sealed class SoftwareReleaseEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }
    public Guid ReleaseId { get; set; }
    public long Seq { get; set; }
    public string Kind { get; set; } = string.Empty;
    public Guid ActorId { get; set; }
    public string Channel { get; set; } = string.Empty;
    public string? ClientId { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
    public string? Environment { get; set; }
    public string? EnvironmentKey { get; set; }
    public string? Action { get; set; }
    public string? Outcome { get; set; }
    public DateTimeOffset? OccurredAt { get; set; }
    public string? CiUrl { get; set; }
    public string? Note { get; set; }
    public Guid? RollbackToReleaseId { get; set; }
    public string? AttemptKey { get; set; }
    public Guid? SupersedesId { get; set; }
    public string? CorrectionReason { get; set; }
    public Guid? ReplacesVoidId { get; set; }
    public long? RootSeq { get; set; }
}

public sealed class SoftwareReleaseCommandReceipt
{
    public Guid ProjectId { get; set; }
    public Guid ActorId { get; set; }
    public Guid ClientRequestId { get; set; }
    public string Operation { get; set; } = string.Empty;
    public Guid TargetId { get; set; }
    public string IntentHash { get; set; } = string.Empty;
    public short FirstStatusCode { get; set; }
    public Guid ReleaseId { get; set; }
    public Guid? ResultId { get; set; }
    public Guid? VoidId { get; set; }
}
