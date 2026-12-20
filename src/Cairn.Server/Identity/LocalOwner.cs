namespace Cairn.Server.Identity;

public sealed class LocalOwner
{
    public static readonly Guid OwnerId = new("40f9a214-8de7-4e2c-8d88-1c89094ecdd5");
    public const string Name = "LocalOwner";
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public string DisplayName => Name;

    public Guid Id { get; set; } = OwnerId;
    public Guid? DefaultWorkspaceId { get; set; }
    public long AuthVersion { get; set; }
    public string? OidcIssuer { get; set; }
    public string? OidcSubject { get; set; }
}
