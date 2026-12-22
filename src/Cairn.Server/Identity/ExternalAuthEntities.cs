using System.Text.RegularExpressions;

namespace Cairn.Server.Identity;

public static partial class ExternalAuthConstants
{
    public const string KindGoogle = "google";
    public const string KindGitHub = "github";
    public const string KindOidc = "oidc";

    public const string GoogleSlug = "google";
    public const string GitHubSlug = "github";
    public const string LegacyEnvSlug = "legacy-env";

    public const string GoogleAuthority = "https://accounts.google.com";
    public const string GitHubAuthority = "https://github.com";

    public const string GitHubAppTypeClassic = "classic_oauth_app";
    public const string GitHubAppTypeApp = "github_app";

    public const string OriginHostManaged = "host_managed";
    public const string OriginDatabase = "database";

    public const string DefaultGoogleScopes = "openid email profile";
    public const string DefaultGitHubClassicScopes = "read:user user:email";
    public const string DefaultOidcScopes = "openid profile email";

    public const string RedirectModeLoopback = "loopback";
    public const string RedirectModeManualCode = "manual_code";

    public const string DeviceStatusPending = "pending";
    public const string DeviceStatusVerified = "verified";
    public const string DeviceStatusApproved = "approved";
    public const string DeviceStatusConsumed = "consumed";
    public const string DeviceStatusDenied = "denied";
    public const string DeviceStatusExpired = "expired";

    public const string DeviceBrowserLoginGrantType = "urn:cairn:params:oauth:grant-type:external_browser_login";

    internal static readonly Guid LegacyBackfillIdentityId = new("7d7d96f0-9b34-4a5d-9b56-000000000001");

    public static readonly IReadOnlySet<string> ReservedSlugs = new HashSet<string>(StringComparer.Ordinal)
    {
        "google", "github", "legacy-env", "default", "local", "oidc", "bind", "login", "callback", "device-authorize"
    };

    [GeneratedRegex(@"^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$", RegexOptions.CultureInvariant)]
    private static partial Regex SlugRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_-]{43}$", RegexOptions.CultureInvariant)]
    private static partial Regex CodeChallengeRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_-]{22,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex ClientStateRegex();

    public static bool IsValidSlug(string? slug) =>
        slug is { Length: >= 1 and <= 64 } && SlugRegex().IsMatch(slug);

    public static bool IsValidCodeChallenge(string? value) =>
        value is { Length: 43 } && CodeChallengeRegex().IsMatch(value);

    public static bool IsValidClientState(string? value) =>
        value is { Length: >= 22 and <= 64 } && ClientStateRegex().IsMatch(value);

    public static string NormalizeIssuer(string issuer)
    {
        var trimmed = issuer.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return trimmed.TrimEnd('/').ToLowerInvariant();
        var builder = new UriBuilder(uri)
        {
            Scheme = uri.Scheme.ToLowerInvariant(),
            Host = uri.Host.ToLowerInvariant(),
            Query = string.Empty,
            Fragment = string.Empty
        };
        var normalized = builder.Uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        return normalized;
    }

    public static bool IsGoogleConsumerEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return false;
        var at = email.LastIndexOf('@');
        if (at <= 0 || at == email.Length - 1) return false;
        var domain = email[(at + 1)..].Trim().ToLowerInvariant();
        return domain is "gmail.com" or "googlemail.com";
    }
}

public sealed class ExternalAuthSetting
{
    public const int SingletonId = 1;

    public int Id { get; set; } = SingletonId;
    public bool AllowLocalLoopbackWithoutLogin { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class ExternalAuthProvider
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Slug { get; set; } = string.Empty;
    public string Kind { get; set; } = ExternalAuthConstants.KindOidc;
    public string? GitHubAppType { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public string Authority { get; set; } = string.Empty;
    public string NormalizedIssuer { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string? ClientSecretProtected { get; set; }
    public string Scopes { get; set; } = string.Empty;
    public string? AllowedOwnerSubject { get; set; }
    public string? AllowedOwnerEmail { get; set; }
    public string? AllowedGoogleHostedDomain { get; set; }
    public bool GoogleSelectAccount { get; set; } = true;
    public bool GitHubSelectAccount { get; set; }
    public int DisplayOrder { get; set; } = 100;
    public int Version { get; set; } = 1;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class OwnerExternalIdentity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OwnerId { get; set; } = LocalOwner.OwnerId;
    public Guid? ProviderId { get; set; }
    public string OriginKind { get; set; } = ExternalAuthConstants.OriginDatabase;
    public string ProviderKind { get; set; } = ExternalAuthConstants.KindOidc;
    public string Issuer { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    public string? ExternalEmail { get; set; }
    public string? ExternalLogin { get; set; }
    public string? DisplayName { get; set; }
    public DateTimeOffset BoundAt { get; set; }
    public DateTimeOffset? LastLoginAt { get; set; }
}

public sealed class PendingExternalBind
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string TokenHash { get; set; } = string.Empty;
    public Guid BindSessionId { get; set; }
    public long BindAuthVersion { get; set; }
    public Guid ProviderId { get; set; }
    public int ProviderVersion { get; set; }
    public string ProviderKind { get; set; } = ExternalAuthConstants.KindOidc;
    public string Issuer { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    public string? ExternalEmail { get; set; }
    public string? ExternalLogin { get; set; }
    public string? DisplayName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
}

public sealed class DeviceLoginRequest
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string HandleHash { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;
    public string? ProviderSlug { get; set; }
    public string CodeChallenge { get; set; } = string.Empty;
    public string ClientState { get; set; } = string.Empty;
    public string RedirectMode { get; set; } = ExternalAuthConstants.RedirectModeLoopback;
    public int? LoopbackPort { get; set; }
    public string Status { get; set; } = ExternalAuthConstants.DeviceStatusPending;
    public int Version { get; set; } = 1;
    public string? PageTokenHash { get; set; }
    public Guid? VerifiedProviderId { get; set; }
    public int? VerifiedProviderVersion { get; set; }
    public Guid? VerifiedExternalIdentityId { get; set; }
    public string? VerifiedIssuer { get; set; }
    public string? VerifiedProviderSlug { get; set; }
    public string? VerifiedProviderDisplayName { get; set; }
    public string? VerifiedIdentitySummary { get; set; }
    public string? VerifiedBrowserTokenHash { get; set; }
    public long? ApprovedAuthVersion { get; set; }
    public string? ExchangeCodeHash { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? CodeExpiresAt { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
    public DateTimeOffset? DeniedAt { get; set; }
}
