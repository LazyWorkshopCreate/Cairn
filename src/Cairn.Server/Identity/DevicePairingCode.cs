namespace Cairn.Server.Identity;

public sealed class DevicePairingCode
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string CodeHash { get; set; } = string.Empty;
    public string TargetKind { get; set; } = string.Empty;
    public string? ClientId { get; set; }
    public string SuggestedDeviceName { get; set; } = string.Empty;
    public long AuthVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}
