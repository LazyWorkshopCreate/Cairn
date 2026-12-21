namespace Cairn.Server.Indexing;

public enum FileIndexState { Pending, Leased, Complete }
public enum LexicalIndexState : short { Pending = 0, Leased = 1, Complete = 2 }
public enum EnrichmentState : short { Pending = 0, Leased = 1, Complete = 2, Skipped = 3 }

public sealed class FileSearchProjection
{
    public Guid FileNodeId { get; set; }
    public Guid TargetRevisionId { get; set; }
    public Guid? IndexedRevisionId { get; set; }
    public string? ExtractedText { get; set; }
    public string? FullContentHash { get; set; }
    public Guid? GeneratedRevisionId { get; set; }
    public string? Summary { get; set; }
    public string[] Tags { get; set; } = [];
    public string? Model { get; set; }
    public string? SystemFingerprint { get; set; }
    public string? PolicyVersion { get; set; }
    public FileIndexState State { get; set; }
    public Guid? LeaseId { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public string? LastErrorCode { get; set; }
    public LexicalIndexState LexicalState { get; set; }
    public Guid? LexicalRevisionId { get; set; }
    public string? LexicalPolicyVersion { get; set; }
    public Guid? LexicalLeaseId { get; set; }
    public DateTimeOffset? LexicalLeaseUntil { get; set; }
    public int LexicalAttempts { get; set; }
    public DateTimeOffset LexicalNextAttemptAt { get; set; }
    public string? LexicalErrorCode { get; set; }
    public EnrichmentState EnrichmentState { get; set; }
    public Guid? EnrichmentLeaseId { get; set; }
    public DateTimeOffset? EnrichmentLeaseUntil { get; set; }
    public int EnrichmentAttempts { get; set; }
    public DateTimeOffset EnrichmentNextAttemptAt { get; set; }
    public string? EnrichmentErrorCode { get; set; }
    public string SecurityRiskLevel { get; set; } = ContentSecurityScanner.RiskNone;
    public string[] SecurityCategories { get; set; } = [];
    public string? SecurityFindingsJson { get; set; }
    public DateTimeOffset? SecurityScannedAt { get; set; }
    public bool NeedsBackfill { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
