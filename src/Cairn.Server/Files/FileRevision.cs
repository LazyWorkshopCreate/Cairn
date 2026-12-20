namespace Cairn.Server.Files;

public sealed class FileRevision
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid FileNodeId { get; set; }
    public Guid AuthorUserId { get; set; }
    public int RevisionNumber { get; set; }
    public string SourceKind { get; set; } = "unknown";
    public string? SourceClientId { get; set; }
    public Guid? ParentRevisionId { get; set; }
    public Guid? RestoredFromRevisionId { get; set; }
    public string? Note { get; set; }
    public string BlobKey { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long Length { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public string SecurityRiskLevel { get; set; } = Cairn.Server.Indexing.ContentSecurityScanner.RiskNone;
    public string[] SecurityCategories { get; set; } = [];
    public string? SecurityFindingsJson { get; set; }
    public DateTimeOffset? SecurityScannedAt { get; set; }
    public string? SecurityPolicyVersion { get; set; }
}
