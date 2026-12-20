namespace Cairn.Server.Indexing;

public enum FileIndexState { Pending, Leased, Complete }

public sealed class FileSearchProjection
{
    public Guid FileNodeId { get; set; }
    public Guid TargetRevisionId { get; set; }
    public Guid? IndexedRevisionId { get; set; }
    public string? ExtractedText { get; set; }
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
    public string SecurityRiskLevel { get; set; } = ContentSecurityScanner.RiskNone;
    public string[] SecurityCategories { get; set; } = [];
    public string? SecurityFindingsJson { get; set; }
    public DateTimeOffset? SecurityScannedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
