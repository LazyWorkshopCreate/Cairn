namespace Cairn.Server.Identity;

public sealed class AuthPolicySetting
{
    public const int DefaultSessionLifetimeHours = 6;
    public const int DefaultRefreshTokenLifetimeDays = 90;
    public const int MinSessionLifetimeHours = 1;
    public const int MaxSessionLifetimeHours = 168;
    public const int MinRefreshTokenLifetimeDays = 1;
    public const int MaxRefreshTokenLifetimeDays = 365;

    public int Id { get; set; } = 1;
    public int SessionLifetimeHours { get; set; } = DefaultSessionLifetimeHours;
    public int RefreshTokenLifetimeDays { get; set; } = DefaultRefreshTokenLifetimeDays;
    public DateTimeOffset UpdatedAt { get; set; }
}
