namespace Cairn.Server.Identity;

public sealed class WebSession
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public long AuthVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset RefreshExpiresAt { get; set; }
    public DateTimeOffset? LastExtendedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string RefreshTokenHash { get; set; } = string.Empty;
    public string? PreviousRefreshTokenHash { get; set; }
    public DateTimeOffset? PreviousRefreshGraceUntil { get; set; }
    public string LoginMethod { get; set; } = "pairing";
    public string? UserAgent { get; set; }
}
