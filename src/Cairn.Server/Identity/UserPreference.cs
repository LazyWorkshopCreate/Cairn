namespace Cairn.Server.Identity;

public sealed class UserPreference
{
    public Guid UserId { get; set; }
    public string PreferenceKey { get; set; } = string.Empty;
    public string ValueJson { get; set; } = "{}";
    public DateTimeOffset UpdatedAt { get; set; }
}
