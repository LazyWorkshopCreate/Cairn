namespace Cairn.Server.Files;

public sealed class FileShareLink
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public Guid FileNodeId { get; set; }
    public string Slug { get; set; } = string.Empty;
    public string? CodeHash { get; set; }
    public string Label { get; set; } = string.Empty;
    public int CodeVersion { get; set; } = 1;
    public bool IncludeSubpages { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? PausedAt { get; set; }
    public DateTimeOffset? DisabledAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public Guid[] AllowedAssetNodeIds { get; set; } = [];
}
