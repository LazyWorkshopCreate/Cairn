using Cairn.Server.Indexing;
using Cairn.Server.Workspaces;

namespace Cairn.Server.Sites;

public sealed class Site
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OwnerUserId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string[] Tags { get; set; } = [];
    public bool IsPublic { get; set; }
    public bool PublicLinksOnly { get; set; }
    /// <summary>
    /// Bumped under the site row lock whenever sharing is enabled or disabled. A link issuer that
    /// pre-checked the sharing state must present the generation it observed so an
    /// disable/re-enable cycle between its pre-check and its write cannot be mistaken for the same
    /// sharing epoch.
    /// </summary>
    public int SharingGeneration { get; set; }
    public string? CustomSubdomain { get; set; }
    public string? CspPolicyJson { get; set; }
    public long MetadataVersion { get; set; }
    public Guid? CurrentReleaseId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class SiteSubdomainReservation
{
    public string Subdomain { get; set; } = string.Empty;
    public Guid? SiteId { get; set; }
    public Guid? ReleasedByUserId { get; set; }
    public DateTimeOffset ReleasedAt { get; set; }
    public DateTimeOffset CooldownUntil { get; set; }
}

public sealed class SitePublicTicket
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid LinkId { get; set; }
    public Guid SiteId { get; set; }
    public string TokenHash { get; set; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
}

public sealed class SiteRelease
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SiteId { get; set; }
    public Guid AuthorUserId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string SecurityRiskLevel { get; set; } = ContentSecurityScanner.RiskNone;
    public string[] SecurityCategories { get; set; } = [];
    public string? SecurityFindingsJson { get; set; }
    public string[] SecurityTags { get; set; } = [];
}

public sealed class SiteAsset
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SiteReleaseId { get; set; }
    public string Path { get; set; } = string.Empty;
    public string NormalizedPath { get; set; } = string.Empty;
    public string BlobKey { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long Length { get; set; }
    public string Sha256 { get; set; } = string.Empty;
}

public sealed class SiteAccessTicket
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SiteId { get; set; }
    public Guid UserId { get; set; }
    public string TokenHash { get; set; } = string.Empty;
    public long AuthVersion { get; set; }
    public bool WebSessionAuthorized { get; set; }
    public string SecurityStamp { get; set; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
}

public sealed class SiteBrowserSession
{
    public long AuthVersion { get; set; }
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SiteId { get; set; }
    public Guid UserId { get; set; }
    public string TokenHash { get; set; } = string.Empty;
    public bool WebSessionAuthorized { get; set; }
    public string SecurityStamp { get; set; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; set; }
}

public sealed class SitePublicLink
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SiteId { get; set; }
    public string Slug { get; set; } = string.Empty;
    public string? CodeHash { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? PausedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}

public sealed class SitePublicSession
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid LinkId { get; set; }
    public string TokenHash { get; set; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; set; }
}
