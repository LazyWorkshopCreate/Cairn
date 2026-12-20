namespace Cairn.Server.Tasks;

public sealed class ProjectWorkflow
{
    public Guid ProjectId { get; set; }
    public string Mode { get; set; } = "inherit";
    public string? PresetKey { get; set; }
    public string? DefinitionJson { get; set; }
    public long Version { get; set; } = 1;
    public Guid UpdatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class AutomationCommandReceipt
{
    public Guid ActorId { get; set; }
    public Guid ClientRequestId { get; set; }
    public string Operation { get; set; } = string.Empty;
    public Guid TargetId { get; set; }
    public string IntentHash { get; set; } = string.Empty;
    public short FirstStatusCode { get; set; }
    public string ResponseSnapshotJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; }
}
