using Cairn.Server.Data;
using Cairn.Server.Hosting;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Identity;

internal sealed class ExternalAuthConfigState
{
    private long version;
    public long Version => Interlocked.Read(ref version);
    public void Invalidate() => Interlocked.Increment(ref version);
}

internal sealed record ResolvedExternalProvider(
    Guid? Id,
    string Slug,
    string Kind,
    string? GitHubAppType,
    string DisplayName,
    bool Enabled,
    bool HostManaged,
    string Authority,
    string NormalizedIssuer,
    string ClientId,
    SecretStatus SecretStatus,
    string? ClientSecret,
    string Scopes,
    string? AllowedOwnerSubject,
    string? AllowedOwnerEmail,
    string? AllowedGoogleHostedDomain,
    bool GoogleSelectAccount,
    bool GitHubSelectAccount,
    int DisplayOrder,
    int Version,
    bool IsBound,
    OwnerExternalIdentity? Binding,
    bool CollidesWithHostManaged = false)
{
    public bool HasPreauthorization =>
        !string.IsNullOrWhiteSpace(AllowedOwnerSubject) || !string.IsNullOrWhiteSpace(AllowedOwnerEmail);

    public bool SecretUsable => Kind switch
    {
        ExternalAuthConstants.KindGoogle => SecretStatus == SecretStatus.Ok && !string.IsNullOrEmpty(ClientSecret),
        ExternalAuthConstants.KindGitHub => SecretStatus == SecretStatus.Ok && !string.IsNullOrEmpty(ClientSecret),
        _ => SecretStatus != SecretStatus.NeedsReentry
    };

    public bool ReadyToEnable => HostManaged || IsBound || HasPreauthorization;

    public bool IsPubliclyVisible =>
        Enabled && !CollidesWithHostManaged && SecretUsable && ReadyToEnable;
}

internal sealed record ResolvedExternalAuthConfig(
    bool ExternalAuthConfigured,
    bool HostManagedPolicy,
    bool EffectiveAllowLocalLoopbackWithoutLogin,
    bool StoredAllowLocalLoopbackWithoutLogin,
    bool LoopbackRequirePairing,
    bool DisableDbExternalAuth,
    IReadOnlyList<ResolvedExternalProvider> AllProviders,
    IReadOnlyList<ResolvedExternalProvider> PublicProviders,
    IReadOnlyList<OwnerExternalIdentity> Bindings)
{
    public bool CanAutoLoopback(HttpRequest request, CanonicalOriginResolver origins) =>
        !LoopbackRequirePairing
        && !ExternalAuthConfigured
        && IsVerifiedDirectLoopback(request, origins);

    public bool CanUseLoopback(HttpRequest request, CanonicalOriginResolver origins) =>
        !LoopbackRequirePairing
        && (ExternalAuthConfigured ? EffectiveAllowLocalLoopbackWithoutLogin : true)
        && IsVerifiedDirectLoopback(request, origins);

    private static bool IsVerifiedDirectLoopback(HttpRequest request, CanonicalOriginResolver origins) =>
        request.HttpContext.Features.Get<RequestTransport>() is { IsDirectLoopback: true }
        && RequestTransport.IsLoopbackHost(request.Host.Host)
        && origins.ForRequest(request) is not null;
}

internal sealed class ExternalAuthConfigurationResolver(
    CairnDbContext db,
    PersonalAuthOptions auth,
    ExternalAuthSecretProtector protector,
    IConfiguration configuration, Vault.VaultPolicy? vault = null)
{
    private ResolvedExternalAuthConfig? cached;
    private readonly bool disableDb = configuration.GetValue("CAIRN_DISABLE_DB_EXTERNAL_AUTH", false);

    public async Task<ResolvedExternalAuthConfig> ResolveAsync(CancellationToken ct)
    {
        if (cached is not null) return cached;

        var hostManagedOidc = auth.Mode == PersonalAuthMode.PersonalOidc && auth.Oidc is not null;
        var allProviders = new List<ResolvedExternalProvider>();
        IReadOnlyList<OwnerExternalIdentity> bindings;
        bool dbAllowLoopback = false;

        if (!disableDb)
        {
            bindings = await db.OwnerExternalIdentities.AsNoTracking()
                .OrderBy(item => item.BoundAt)
                .ToListAsync(ct);
            var settings = await db.ExternalAuthSettings.AsNoTracking()
                .SingleOrDefaultAsync(row => row.Id == ExternalAuthSetting.SingletonId, ct);
            dbAllowLoopback = settings?.AllowLocalLoopbackWithoutLogin ?? false;
        }
        else
        {
            bindings = [];
        }

        var bindingByIssuerAndOrigin = bindings
            .GroupBy(b => (Issuer: ExternalAuthConstants.NormalizeIssuer(b.Issuer), b.OriginKind))
            .ToDictionary(g => g.Key, g => g.First());

        string? hostManagedIssuer = null;
        if (hostManagedOidc)
        {
            var oidc = auth.Oidc!;
            var normalized = ExternalAuthConstants.NormalizeIssuer(oidc.Authority);
            hostManagedIssuer = normalized;
            bindingByIssuerAndOrigin.TryGetValue((normalized, ExternalAuthConstants.OriginHostManaged), out var existingBinding);
            var isGoogle = string.Equals(normalized, ExternalAuthConstants.GoogleAuthority, StringComparison.Ordinal);
            allProviders.Add(new ResolvedExternalProvider(
                Id: null,
                Slug: ExternalAuthConstants.LegacyEnvSlug,
                Kind: isGoogle ? ExternalAuthConstants.KindGoogle : ExternalAuthConstants.KindOidc,
                GitHubAppType: null,
                DisplayName: isGoogle ? "Google" : "OIDC",
                Enabled: true,
                HostManaged: true,
                Authority: oidc.Authority,
                NormalizedIssuer: normalized,
                ClientId: oidc.ClientId,
                SecretStatus: string.IsNullOrEmpty(oidc.ClientSecret) ? SecretStatus.Missing : SecretStatus.Ok,
                ClientSecret: oidc.ClientSecret,
                Scopes: oidc.Scopes,
                AllowedOwnerSubject: oidc.OwnerSubject,
                AllowedOwnerEmail: oidc.OwnerEmail,
                AllowedGoogleHostedDomain: null,
                GoogleSelectAccount: isGoogle,
                GitHubSelectAccount: false,
                DisplayOrder: 0,
                Version: 1,
                IsBound: existingBinding is not null,
                Binding: existingBinding));
        }

        if (!disableDb)
        {
            var rows = await db.ExternalAuthProviders.AsNoTracking()
                .OrderBy(row => row.DisplayOrder)
                .ThenBy(row => row.Slug)
                .ToListAsync(ct);

            foreach (var row in rows)
            {
                var secret = protector.TryUnprotect(row.Id, row.ClientSecretProtected);
                bindingByIssuerAndOrigin.TryGetValue((row.NormalizedIssuer, ExternalAuthConstants.OriginDatabase), out var existingBinding);
                var collidesWithHost = hostManagedIssuer is not null
                    && string.Equals(row.NormalizedIssuer, hostManagedIssuer, StringComparison.Ordinal);
                allProviders.Add(new ResolvedExternalProvider(
                    Id: row.Id,
                    Slug: row.Slug,
                    Kind: row.Kind,
                    GitHubAppType: row.GitHubAppType,
                    DisplayName: row.DisplayName,
                    Enabled: row.Enabled,
                    HostManaged: false,
                    Authority: row.Authority,
                    NormalizedIssuer: row.NormalizedIssuer,
                    ClientId: row.ClientId,
                    SecretStatus: secret.Status,
                    ClientSecret: secret.Value,
                    Scopes: row.Scopes,
                    AllowedOwnerSubject: row.AllowedOwnerSubject,
                    AllowedOwnerEmail: row.AllowedOwnerEmail,
                    AllowedGoogleHostedDomain: row.AllowedGoogleHostedDomain,
                    GoogleSelectAccount: row.GoogleSelectAccount,
                    GitHubSelectAccount: row.GitHubSelectAccount,
                    DisplayOrder: row.DisplayOrder,
                    Version: row.Version,
                    IsBound: existingBinding is not null,
                    Binding: existingBinding,
                    CollidesWithHostManaged: collidesWithHost));
            }
        }

        // Sticky semantics: once host-managed OIDC or ANY DB provider is enabled (even if NeedsReentry or IdP is down),
        // auto loopback bootstrap MUST stay disabled.
        var externalAuthConfigured = hostManagedOidc || allProviders.Any(p => !p.HostManaged && p.Enabled);
        var hostManagedPolicy = hostManagedOidc;
        var storedAllowLoopback = auth.LoopbackRequirePairing
            ? false
            : hostManagedOidc
                ? auth.Oidc!.AllowLocalLoopbackWithoutLogin
                : dbAllowLoopback;
        var effectiveAllowLoopback = auth.LoopbackRequirePairing
            ? false
            : hostManagedOidc
                ? auth.Oidc!.AllowLocalLoopbackWithoutLogin
                : externalAuthConfigured
                    ? dbAllowLoopback
                    : true;

        var publicProviders = allProviders
            .Where(p => p.IsPubliclyVisible)
            .OrderBy(p => p.DisplayOrder)
            .ThenBy(p => p.Slug, StringComparer.Ordinal)
            .ToArray();

        cached = new ResolvedExternalAuthConfig(
            ExternalAuthConfigured: externalAuthConfigured,
            HostManagedPolicy: hostManagedPolicy,
            EffectiveAllowLocalLoopbackWithoutLogin: effectiveAllowLoopback,
            StoredAllowLocalLoopbackWithoutLogin: storedAllowLoopback,
            LoopbackRequirePairing: auth.LoopbackRequirePairing || vault?.Current.RequirePairing == true,
            DisableDbExternalAuth: disableDb,
            AllProviders: allProviders,
            PublicProviders: publicProviders,
            Bindings: bindings);
        return cached;
    }

    public async Task<bool> CanUseLoopbackAsync(HttpRequest request, CanonicalOriginResolver origins, CancellationToken ct) =>
        (await ResolveAsync(ct)).CanUseLoopback(request, origins);

    public async Task<bool> CanAutoLoopbackAsync(HttpRequest request, CanonicalOriginResolver origins, CancellationToken ct) =>
        (await ResolveAsync(ct)).CanAutoLoopback(request, origins);

    public async Task<bool> IsDeviceLoginEligibleAsync(LocalOwner owner, DeviceLoginRequest row, CancellationToken ct)
    {
        if (row.VerifiedExternalIdentityId is not { } identityId)
            return false;
        var identity = await db.OwnerExternalIdentities.AsNoTracking()
            .SingleOrDefaultAsync(b => b.Id == identityId, ct);
        if (identity is null || !string.Equals(identity.Issuer, row.VerifiedIssuer, StringComparison.Ordinal))
            return false;

        var hostManagedOidc = auth.Mode == PersonalAuthMode.PersonalOidc && auth.Oidc is not null;
        if (row.VerifiedProviderSlug == ExternalAuthConstants.LegacyEnvSlug && row.VerifiedProviderId is null)
        {
            if (!hostManagedOidc)
                return false;
            var normalizedAuthority = ExternalAuthConstants.NormalizeIssuer(auth.Oidc!.Authority);
            var secretUsable = !string.Equals(normalizedAuthority, ExternalAuthConstants.GoogleAuthority, StringComparison.Ordinal)
                || !string.IsNullOrEmpty(auth.Oidc.ClientSecret);
            return identity.OriginKind == ExternalAuthConstants.OriginHostManaged
                && secretUsable
                && string.Equals(auth.Oidc!.Authority, row.VerifiedIssuer, StringComparison.Ordinal)
                && string.Equals(owner.OidcIssuer, row.VerifiedIssuer, StringComparison.Ordinal)
                && string.Equals(owner.OidcSubject, identity.Subject, StringComparison.Ordinal);
        }

        if (disableDb || identity.OriginKind != ExternalAuthConstants.OriginDatabase || row.VerifiedProviderId is not { } providerId)
            return false;

        var dbProvider = await db.ExternalAuthProviders.AsNoTracking()
            .SingleOrDefaultAsync(p => p.Id == providerId, ct);
        if (dbProvider is null || !dbProvider.Enabled || dbProvider.Version != row.VerifiedProviderVersion)
            return false;

        if (hostManagedOidc
            && string.Equals(ExternalAuthConstants.NormalizeIssuer(auth.Oidc!.Authority), dbProvider.NormalizedIssuer, StringComparison.Ordinal))
            return false;

        var secret = protector.TryUnprotect(dbProvider.Id, dbProvider.ClientSecretProtected);
        if (dbProvider.Kind is ExternalAuthConstants.KindGoogle or ExternalAuthConstants.KindGitHub)
            return secret.Status == SecretStatus.Ok && !string.IsNullOrEmpty(secret.Value);
        return secret.Status != SecretStatus.NeedsReentry;
    }

    public void ClearRequestCache() => cached = null;
}
