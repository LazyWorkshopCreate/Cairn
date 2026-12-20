namespace Cairn.Server.Indexing;

public enum IndexRunOutcome { Running, Succeeded, Failed, Skipped, Superseded, Interrupted }

public sealed class IndexRun
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string ResourceType { get; set; } = string.Empty;
    public Guid ResourceId { get; set; }
    public string ResourceName { get; set; } = string.Empty;
    public Guid TargetVersionId { get; set; }
    public int Attempt { get; set; }
    public IndexRunOutcome Outcome { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public int? DurationMs { get; set; }
    public string? Model { get; set; }
    public int? PromptTokens { get; set; }
    public int? PromptCacheHitTokens { get; set; }
    public int? PromptCacheMissTokens { get; set; }
    public int? CompletionTokens { get; set; }
    public int? TotalTokens { get; set; }
    public string? ErrorCode { get; set; }
    public string? SecurityRiskLevel { get; set; }
    public string[] SecurityCategories { get; set; } = [];
    public string? SecurityFindingsJson { get; set; }
}
