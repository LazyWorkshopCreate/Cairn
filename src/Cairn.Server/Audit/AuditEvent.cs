
namespace Cairn.Server.Audit;

public sealed class AuditEvent
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? ParentOperationId { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
    public Guid? ActorUserId { get; set; }
    public string AuthMethod { get; set; } = string.Empty;
    // 设备令牌所属公共客户端（cairn-cli / cairn-desktop）；Web 会话为空。
    // 用于审计中区分 CLI 与桌面端，不改变现有 AuthMethod 语义。
    public string? ClientId { get; set; }
    public string Method { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public int StatusCode { get; set; }
    public string TraceId { get; set; } = string.Empty;
    public string? Channel { get; set; }
    public string? Action { get; set; }
    public string? ResourceType { get; set; }
    public Guid? ResourceId { get; set; }
    public Guid? WorkspaceId { get; set; }
    public Guid? AccessLinkId { get; set; }
    // The scoped public read budget identity. Raw network addresses are never stored here.
    public string? DesktopSyncPhase { get; set; }
    public bool? IfNoneMatchPresent { get; set; }
    public string? Outcome { get; set; }
    public string? ReasonCode { get; set; }
    public string? ChangeDetailsJson { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public long? DeliveredBytes { get; set; }
    public int? ResultCount { get; set; }

}
