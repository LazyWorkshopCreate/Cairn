namespace Cairn.Server.Files;

public sealed class HtmlPreviewTicket
{
    public Guid Id { get; set; }
    public string TokenHash { get; set; } = string.Empty;
    public Guid WorkspaceId { get; set; }
    public Guid FileNodeId { get; set; }
    public Guid RevisionId { get; set; }
    public Guid UserId { get; set; }
    public long AuthVersion { get; set; }
    public string BridgeNonce { get; set; } = string.Empty;
    public string Theme { get; set; } = "light";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
}
