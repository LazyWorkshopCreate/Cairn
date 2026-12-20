namespace Cairn.Server.Discussions;

public enum DiscussionAnchorKind
{
    None = 0,
    TextQuote = 1
}

public enum DiscussionAnchorState
{
    Unanchored = 0,
    Anchored = 1,
    Moved = 2,
    Orphaned = 3
}

public enum DiscussionThreadState
{
    Open = 0,
    Resolved = 1,
    Archived = 2
}

public enum DiscussionDeletionKind
{
    Self = 1,
    OwnerModeration = 2
}

/// <summary>
/// 一个文档节点上的讨论单元。批注 = 首条带锚点的 thread；文档级评论 = 无锚点 thread。
/// 历史整数按 ADR-0003 A1 固定，不复用 FileNodeKind。
/// </summary>
public sealed class DiscussionThread
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public Guid FileNodeId { get; set; }
    /// <summary>创建幂等键：重试 / 双击 / 桌面切网络时复用同一 thread（设计 §7.4）。</summary>
    public Guid? ClientThreadId { get; set; }
    public Guid SourceRevisionId { get; set; }
    public DiscussionAnchorKind AnchorKind { get; set; }
    public string? AnchorExact { get; set; }
    public string? AnchorPrefix { get; set; }
    public string? AnchorSuffix { get; set; }
    public int? AnchorStart { get; set; }
    public int? AnchorEnd { get; set; }
    public string? BlockKey { get; set; }
    public string? BlockTextSha256 { get; set; }
    public string NormalizationProfile { get; set; } = NormalizedTextService.Profile;
    public string? NormalizedTextSha256 { get; set; }
    public DiscussionAnchorState AnchorState { get; set; } = DiscussionAnchorState.Unanchored;
    public int? ResolvedStart { get; set; }
    public int? ResolvedEnd { get; set; }
    public string? ResolvedBlockKey { get; set; }
    public Guid? AnchorCheckedRevisionId { get; set; }
    public string? AnchorCheckedProfile { get; set; }
    public DiscussionThreadState State { get; set; } = DiscussionThreadState.Open;
    public long Version { get; set; } = 1;
    public Guid CreatedByUserId { get; set; }
    public Guid? ResolvedByUserId { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    public Guid? ResolvedRevisionId { get; set; }
    public Guid? ReanchoredRevisionId { get; set; }
    public DateTimeOffset? ReanchoredAt { get; set; }
    public Guid? ReanchoredByUserId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset LastActivityAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}

public sealed class DiscussionComment
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ThreadId { get; set; }
    public Guid? ClientCommentId { get; set; }
    public Guid AuthorUserId { get; set; }
    public string AuthorDisplayName { get; set; } = string.Empty;
    public string BodyText { get; set; } = string.Empty;
    public long Version { get; set; } = 1;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? EditedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public Guid? DeletedByUserId { get; set; }
    public DiscussionDeletionKind? DeletionKind { get; set; }
}

/// <summary>
/// 按不可变 revision + 归一化 profile 缓存的文本投影。revision 不可变，投影永不失效。
/// NormalizedText 含正文，按正文同级 ACL 保护，不进索引 / 日志 / 审计详情。
/// </summary>
public sealed class DiscussionTextProjection
{
    public Guid RevisionId { get; set; }
    public string Profile { get; set; } = NormalizedTextService.Profile;
    public string NormalizedText { get; set; } = string.Empty;
    public string BlocksJson { get; set; } = "[]";
    public string Sha256 { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}
