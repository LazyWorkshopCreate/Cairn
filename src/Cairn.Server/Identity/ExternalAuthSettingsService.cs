using System.Security.Cryptography;
using Cairn.Server.Data;
using Cairn.Server.Hosting;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Identity;

public sealed record OwnerExternalIdentityDto(
    Guid Id,
    Guid? ProviderId,
    string OriginKind,
    string ProviderKind,
    string Issuer,
    string Subject,
    string? ExternalEmail,
    string? ExternalLogin,
    string? DisplayName,
    DateTimeOffset BoundAt,
    DateTimeOffset? LastLoginAt);

public sealed record ExternalAuthProviderDto(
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
    bool HasSecret,
    bool SecretNeedsReentry,
    string Scopes,
    string? AllowedOwnerSubject,
    string? AllowedOwnerEmail,
    string? AllowedGoogleHostedDomain,
    bool GoogleSelectAccount,
    bool GitHubSelectAccount,
    int DisplayOrder,
    int Version,
    bool ReadyToEnable,
    bool IsBound,
    string CallbackUri,
    OwnerExternalIdentityDto? Binding,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? UpdatedAt);

public sealed record ExternalAuthSettingsDto(
    bool HostManagedPolicy,
    bool AllowLocalLoopbackWithoutLogin,
    bool LoopbackRequirePairing,
    string CanonicalOrigin,
    bool PublicOriginIsHttps,
    bool OutboundProxyConfigured,
    bool ProxyAllowCustomOidc,
    bool AllowPrivateOidcHosts,
    bool DisableDbExternalAuth,
    bool ExternalAuthConfigured,
    IReadOnlyList<ExternalAuthProviderDto> Providers,
    IReadOnlyList<OwnerExternalIdentityDto> Bindings);

public sealed record ExternalAuthPolicyUpdateRequest(bool AllowLocalLoopbackWithoutLogin);

public sealed record CreateExternalAuthProviderRequest(
    string Kind,
    string? Slug,
    string? GitHubAppType,
    string DisplayName,
    string? Authority,
    string ClientId,
    string? ClientSecret,
    string? Scopes,
    string? AllowedOwnerSubject,
    string? AllowedOwnerEmail,
    string? AllowedGoogleHostedDomain,
    bool? GoogleSelectAccount,
    bool? GitHubSelectAccount,
    int? DisplayOrder,
    bool Enabled);

public sealed record UpdateExternalAuthProviderRequest(
    int Version,
    string? Kind,
    string? Slug,
    string? Authority,
    string? GitHubAppType,
    string DisplayName,
    string ClientId,
    string? ClientSecret,
    string? Scopes,
    string? AllowedOwnerSubject,
    string? AllowedOwnerEmail,
    string? AllowedGoogleHostedDomain,
    bool? GoogleSelectAccount,
    bool? GitHubSelectAccount,
    int? DisplayOrder,
    bool Enabled);

internal sealed record CompleteBindResponse(OwnerExternalIdentityDto Binding);

internal sealed record ExternalAuthOpResult<T>(
    int StatusCode,
    T? Value = default,
    string? Error = null,
    string? Message = null,
    int? CurrentVersion = null,
    string? CanonicalOrigin = null)
{
    internal bool Ok => StatusCode is >= 200 and < 300;
    internal static ExternalAuthOpResult<T> Success(T value, int status = StatusCodes.Status200OK) => new(status, value);
    internal static ExternalAuthOpResult<T> Fail(
        int status,
        string error,
        string message,
        int? currentVersion = null,
        string? canonicalOrigin = null) => new(status, default, error, message, currentVersion, canonicalOrigin);
}

internal sealed class ExternalAuthSettingsService(
    CairnDbContext db,
    ExternalAuthConfigurationResolver resolver,
    ExternalAuthSecretProtector protector,
    ExternalAuthConfigState configState,
    ExternalAuthOutboundOptions outbound,
    OidcExternalAuthAdapter oidcAdapter,
    GitHubExternalAuthAdapter gitHubAdapter,
    OidcTransactionCookie txCookie,
    CanonicalUrlBuilder urls,
    TimeProvider clock, Vault.VaultRuntime runtime)
{
    internal async Task<ExternalAuthSettingsDto> GetAsync(CancellationToken ct)
    {
        var resolved = await resolver.ResolveAsync(ct);
        var origin = urls.Origin;
        var providerTimestamps = await db.ExternalAuthProviders.AsNoTracking()
            .ToDictionaryAsync(p => p.Id, p => (p.CreatedAt, p.UpdatedAt), ct);

        var providerDtos = resolved.AllProviders
            .OrderBy(p => p.DisplayOrder)
            .ThenBy(p => p.Slug, StringComparer.Ordinal)
            .Select(p =>
            {
                DateTimeOffset? createdAt = null;
                DateTimeOffset? updatedAt = null;
                if (p.Id is { } id && providerTimestamps.TryGetValue(id, out var ts))
                {
                    createdAt = ts.CreatedAt;
                    updatedAt = ts.UpdatedAt;
                }
                return ToDto(p, origin, createdAt, updatedAt);
            })
            .ToArray();

        return new ExternalAuthSettingsDto(
            HostManagedPolicy: resolved.HostManagedPolicy,
            AllowLocalLoopbackWithoutLogin: resolved.StoredAllowLocalLoopbackWithoutLogin,
            LoopbackRequirePairing: resolved.LoopbackRequirePairing,
            CanonicalOrigin: origin,
            PublicOriginIsHttps: origin.StartsWith("https://", StringComparison.OrdinalIgnoreCase),
            OutboundProxyConfigured: outbound.OutboundProxy is not null,
            ProxyAllowCustomOidc: outbound.ProxyAllowCustomOidc,
            AllowPrivateOidcHosts: outbound.AllowPrivateOidcHosts,
            DisableDbExternalAuth: resolved.DisableDbExternalAuth,
            ExternalAuthConfigured: resolved.ExternalAuthConfigured,
            Providers: providerDtos,
            Bindings: resolved.Bindings.Select(ToDto).ToArray());
    }

    internal async Task<ExternalAuthOpResult<ExternalAuthSettingsDto>> UpdatePolicyAsync(
        ExternalAuthPolicyUpdateRequest request,
        CancellationToken ct)
    {
        var resolved = await resolver.ResolveAsync(ct);
        if (resolved.HostManagedPolicy)
            return ExternalAuthOpResult<ExternalAuthSettingsDto>.Fail(409, "host_managed", "登录策略由服务端环境变量托管。");
        if (resolved.DisableDbExternalAuth)
            return ExternalAuthOpResult<ExternalAuthSettingsDto>.Fail(409, "db_external_auth_disabled", "当前已通过 CAIRN_DISABLE_DB_EXTERNAL_AUTH 应急禁用数据库外部认证配置。");

        var now = clock.GetUtcNow();
        var row = await db.ExternalAuthSettings.SingleOrDefaultAsync(s => s.Id == ExternalAuthSetting.SingletonId, ct);
        if (row is null)
        {
            db.ExternalAuthSettings.Add(new ExternalAuthSetting
            {
                Id = ExternalAuthSetting.SingletonId,
                AllowLocalLoopbackWithoutLogin = request.AllowLocalLoopbackWithoutLogin,
                UpdatedAt = now
            });
        }
        else
        {
            row.AllowLocalLoopbackWithoutLogin = request.AllowLocalLoopbackWithoutLogin;
            row.UpdatedAt = now;
        }
        await db.SaveChangesAsync(ct);
        resolver.ClearRequestCache();
        configState.Invalidate();
        return ExternalAuthOpResult<ExternalAuthSettingsDto>.Success(await GetAsync(ct));
    }

    internal async Task<ExternalAuthOpResult<ExternalAuthProviderDto>> CreateProviderAsync(
        CreateExternalAuthProviderRequest request,
        CancellationToken ct)
    {
        var resolvedPrecheck = await resolver.ResolveAsync(ct);
        if (resolvedPrecheck.DisableDbExternalAuth)
            return FailProvider(409, "db_external_auth_disabled", "当前已通过 CAIRN_DISABLE_DB_EXTERNAL_AUTH 应急禁用数据库外部认证配置。");

        var kind = request.Kind?.Trim() ?? string.Empty;
        if (kind is not (ExternalAuthConstants.KindGoogle or ExternalAuthConstants.KindGitHub or ExternalAuthConstants.KindOidc))
            return FailProvider(400, "invalid_kind", "不支持的提供商类型。");

        var displayName = request.DisplayName?.Trim() ?? string.Empty;
        if (displayName.Length is 0 or > 80)
            return FailProvider(400, "invalid_display_name", "显示名称长度必须为 1–80 个字符。");

        var clientId = request.ClientId?.Trim() ?? string.Empty;
        if (clientId.Length is 0 or > 256)
            return FailProvider(400, "invalid_client_id", "ClientId 长度必须为 1–256 个字符。");

        string slug;
        string authority;
        string? gitHubAppType = null;
        string scopes;

        if (kind == ExternalAuthConstants.KindGoogle)
        {
            slug = ExternalAuthConstants.GoogleSlug;
            authority = ExternalAuthConstants.GoogleAuthority;
            scopes = NormalizeScopes(request.Scopes, ExternalAuthConstants.DefaultGoogleScopes);
            if (string.IsNullOrWhiteSpace(request.ClientSecret))
                return FailProvider(400, "secret_required", "Google 登录必须提供 ClientSecret。");
        }
        else if (kind == ExternalAuthConstants.KindGitHub)
        {
            slug = ExternalAuthConstants.GitHubSlug;
            authority = ExternalAuthConstants.GitHubAuthority;
            gitHubAppType = string.IsNullOrWhiteSpace(request.GitHubAppType)
                ? ExternalAuthConstants.GitHubAppTypeClassic
                : request.GitHubAppType.Trim();
            if (gitHubAppType is not (ExternalAuthConstants.GitHubAppTypeClassic or ExternalAuthConstants.GitHubAppTypeApp))
                return FailProvider(400, "invalid_github_app_type", "GitHub 应用类型必须为 classic_oauth_app 或 github_app。");
            scopes = gitHubAppType == ExternalAuthConstants.GitHubAppTypeApp
                ? NormalizeScopes(request.Scopes, string.Empty)
                : NormalizeScopes(request.Scopes, ExternalAuthConstants.DefaultGitHubClassicScopes);
            if (string.IsNullOrWhiteSpace(request.ClientSecret))
                return FailProvider(400, "secret_required", "GitHub 登录必须提供 ClientSecret。");
        }
        else
        {
            slug = request.Slug?.Trim() ?? string.Empty;
            if (!ExternalAuthConstants.IsValidSlug(slug) || ExternalAuthConstants.ReservedSlugs.Contains(slug))
                return FailProvider(400, "invalid_slug", "自定义 OIDC Slug 非法或使用了保留名称。");
            authority = request.Authority?.Trim() ?? string.Empty;
            if (authority.Length is 0 or > 512 || !PersonalOidcOptions.TryEndpoint(authority, allowQuery: false, out _))
                return FailProvider(400, "invalid_authority", "OIDC Authority 必须是 HTTPS 地址或本机回环 HTTP 地址。");
            scopes = NormalizeScopes(request.Scopes, ExternalAuthConstants.DefaultOidcScopes);
        }

        var allowedSubject = NonBlank(request.AllowedOwnerSubject)?.Trim();
        var allowedEmail = NonBlank(request.AllowedOwnerEmail)?.Trim();
        var allowedHd = kind == ExternalAuthConstants.KindGoogle ? NonBlank(request.AllowedGoogleHostedDomain)?.Trim() : null;

        if (!ValidatePreauth(kind, scopes, allowedSubject, allowedEmail, out var preauthErr))
            return FailProvider(400, "invalid_preauth", preauthErr!);

        var normalizedIssuer = ExternalAuthConstants.NormalizeIssuer(authority);
        if (kind == ExternalAuthConstants.KindOidc
            && normalizedIssuer is ExternalAuthConstants.GoogleAuthority or ExternalAuthConstants.GitHubAuthority)
            return FailProvider(400, "use_builtin_provider", "请使用内置 Google 或 GitHub 提供商类型配置该平台。");

        var resolved = resolvedPrecheck;
        if (resolved.AllProviders.Any(p => p.HostManaged && string.Equals(p.NormalizedIssuer, normalizedIssuer, StringComparison.Ordinal)))
            return FailProvider(409, "issuer_conflict", "该 Issuer 已被环境变量托管提供商占用。");

        var now = clock.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Strict lock order: local_owner -> external_auth_providers -> owner_external_identities
        _ = await db.Owners.FromSqlInterpolated(
            $"""SELECT * FROM local_owner WHERE "Id" = {LocalOwner.OwnerId} FOR UPDATE""").SingleAsync(ct);
        var allProviders = await db.ExternalAuthProviders.FromSqlInterpolated(
            $"""SELECT * FROM external_auth_providers FOR UPDATE""").ToListAsync(ct);
        if (allProviders.Any(p => string.Equals(p.Slug, slug, StringComparison.Ordinal)))
            return FailProvider(409, "slug_conflict", "该 Slug 已被其他提供商使用。");
        if (allProviders.Any(p => string.Equals(p.NormalizedIssuer, normalizedIssuer, StringComparison.Ordinal)))
            return FailProvider(409, "issuer_conflict", "该 Issuer 已被其他提供商使用。");

        var allDbBindings = await db.OwnerExternalIdentities.FromSqlInterpolated(
            $"""SELECT * FROM owner_external_identities FOR UPDATE""").ToListAsync(ct);
        var matchingBinding = allDbBindings.FirstOrDefault(b => string.Equals(
            ExternalAuthConstants.NormalizeIssuer(b.Issuer), normalizedIssuer, StringComparison.Ordinal));
        if (matchingBinding is { OriginKind: ExternalAuthConstants.OriginHostManaged })
            return FailProvider(409, "issuer_conflict", "该 Issuer 已被宿主托管的身份绑定占用。");
        var hasBinding = matchingBinding is not null;
        var hasPreauth = allowedSubject is not null || allowedEmail is not null;
        if (request.Enabled && !hasBinding && !hasPreauth)
            return FailProvider(400, "binding_or_preauth_required", "启用提供商前必须先绑定账号或配置预授权规则。");

        var entity = new ExternalAuthProvider
        {
            Id = Guid.NewGuid(),
            Slug = slug,
            Kind = kind,
            GitHubAppType = gitHubAppType,
            DisplayName = displayName,
            Enabled = request.Enabled,
            Authority = authority,
            NormalizedIssuer = normalizedIssuer,
            ClientId = clientId,
            Scopes = scopes,
            AllowedOwnerSubject = allowedSubject,
            AllowedOwnerEmail = allowedEmail,
            AllowedGoogleHostedDomain = allowedHd,
            GoogleSelectAccount = kind == ExternalAuthConstants.KindGoogle ? (request.GoogleSelectAccount ?? true) : false,
            GitHubSelectAccount = kind == ExternalAuthConstants.KindGitHub ? (request.GitHubSelectAccount ?? false) : false,
            DisplayOrder = request.DisplayOrder ?? (kind == ExternalAuthConstants.KindGoogle ? 10 : kind == ExternalAuthConstants.KindGitHub ? 20 : 100),
            Version = 1,
            CreatedAt = now,
            UpdatedAt = now
        };
        if (!string.IsNullOrWhiteSpace(request.ClientSecret))
            entity.ClientSecretProtected = protector.Protect(entity.Id, request.ClientSecret);

        db.ExternalAuthProviders.Add(entity);
        // Re-link any orphaned database binding for the same normalized issuer inside the same transaction.
        if (matchingBinding is { OriginKind: ExternalAuthConstants.OriginDatabase, ProviderId: null })
            matchingBinding.ProviderId = entity.Id;

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        resolver.ClearRequestCache();
        configState.Invalidate();

        var refreshed = (await resolver.ResolveAsync(ct)).AllProviders.Single(p => p.Id == entity.Id);
        return ExternalAuthOpResult<ExternalAuthProviderDto>.Success(
            ToDto(refreshed, urls.Origin, entity.CreatedAt, entity.UpdatedAt),
            StatusCodes.Status201Created);
    }

    internal async Task<ExternalAuthOpResult<ExternalAuthProviderDto>> UpdateProviderAsync(
        Guid id,
        UpdateExternalAuthProviderRequest request,
        CancellationToken ct)
    {
        if (request.Version < 1)
            return FailProvider(400, "version_required", "更新提供商必须提供有效的 version。");
        var resolvedPrecheck = await resolver.ResolveAsync(ct);
        if (resolvedPrecheck.DisableDbExternalAuth)
            return FailProvider(409, "db_external_auth_disabled", "当前已通过 CAIRN_DISABLE_DB_EXTERNAL_AUTH 应急禁用数据库外部认证配置。");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Strict lock order: local_owner -> external_auth_providers
        _ = await db.Owners.FromSqlInterpolated(
            $"""SELECT * FROM local_owner WHERE "Id" = {LocalOwner.OwnerId} FOR UPDATE""").SingleAsync(ct);
        var entity = await db.ExternalAuthProviders.FromSqlInterpolated(
            $"""SELECT * FROM external_auth_providers WHERE "Id" = {id} FOR UPDATE""").SingleOrDefaultAsync(ct);
        if (entity is null)
            return FailProvider(404, "not_found", "未找到指定的提供商。");

        if (entity.Version != request.Version)
            return ExternalAuthOpResult<ExternalAuthProviderDto>.Fail(409, "version_conflict", "配置已被其他窗口修改，请刷新后重试。", currentVersion: entity.Version);

        // Kind, Slug, and Authority are strictly immutable after creation.
        if ((request.Kind is not null && !string.Equals(request.Kind.Trim(), entity.Kind, StringComparison.Ordinal))
            || (request.Slug is not null && !string.Equals(request.Slug.Trim(), entity.Slug, StringComparison.Ordinal))
            || (request.Authority is not null && !string.Equals(request.Authority.Trim(), entity.Authority, StringComparison.Ordinal)))
        {
            return FailProvider(400, "immutable_field", "Kind、Slug 与 Authority 创建后不可修改。");
        }

        var resolved = await resolver.ResolveAsync(ct);
        if (resolved.AllProviders.Any(p => p.HostManaged && string.Equals(p.NormalizedIssuer, entity.NormalizedIssuer, StringComparison.Ordinal)))
            return FailProvider(409, "issuer_conflict", "该 Issuer 已被环境变量托管提供商占用。");

        var displayName = request.DisplayName?.Trim() ?? string.Empty;
        if (displayName.Length is 0 or > 80)
            return FailProvider(400, "invalid_display_name", "显示名称长度必须为 1–80 个字符。");

        var clientId = request.ClientId?.Trim() ?? string.Empty;
        if (clientId.Length is 0 or > 256)
            return FailProvider(400, "invalid_client_id", "ClientId 长度必须为 1–256 个字符。");

        string? gitHubAppType = entity.GitHubAppType;
        string scopes;
        if (entity.Kind == ExternalAuthConstants.KindGitHub)
        {
            gitHubAppType = string.IsNullOrWhiteSpace(request.GitHubAppType)
                ? entity.GitHubAppType ?? ExternalAuthConstants.GitHubAppTypeClassic
                : request.GitHubAppType.Trim();
            if (gitHubAppType is not (ExternalAuthConstants.GitHubAppTypeClassic or ExternalAuthConstants.GitHubAppTypeApp))
                return FailProvider(400, "invalid_github_app_type", "GitHub 应用类型必须为 classic_oauth_app 或 github_app。");
            scopes = request.Scopes is null
                ? entity.Scopes
                : (gitHubAppType == ExternalAuthConstants.GitHubAppTypeApp
                    ? NormalizeScopes(request.Scopes, string.Empty)
                    : NormalizeScopes(request.Scopes, ExternalAuthConstants.DefaultGitHubClassicScopes));
        }
        else if (entity.Kind == ExternalAuthConstants.KindGoogle)
        {
            scopes = request.Scopes is null
                ? entity.Scopes
                : NormalizeScopes(request.Scopes, ExternalAuthConstants.DefaultGoogleScopes);
        }
        else
        {
            scopes = request.Scopes is null
                ? entity.Scopes
                : NormalizeScopes(request.Scopes, ExternalAuthConstants.DefaultOidcScopes);
        }

        var allowedSubject = NonBlank(request.AllowedOwnerSubject)?.Trim();
        var allowedEmail = NonBlank(request.AllowedOwnerEmail)?.Trim();
        var allowedHd = entity.Kind == ExternalAuthConstants.KindGoogle ? NonBlank(request.AllowedGoogleHostedDomain)?.Trim() : null;

        if (!ValidatePreauth(entity.Kind, scopes, allowedSubject, allowedEmail, out var preauthErr))
            return FailProvider(400, "invalid_preauth", preauthErr!);

        // Changing ClientId clears existing ciphertext and requires a new secret for Google/GitHub or previously confidential clients.
        var clientIdChanged = !string.Equals(entity.ClientId, clientId, StringComparison.Ordinal);
        var hadExistingSecret = !string.IsNullOrEmpty(entity.ClientSecretProtected);
        var hasNewSecret = !string.IsNullOrWhiteSpace(request.ClientSecret);
        if (clientIdChanged)
        {
            entity.ClientSecretProtected = null;
            var requiresSecretOnChange = entity.Kind is ExternalAuthConstants.KindGoogle or ExternalAuthConstants.KindGitHub
                || hadExistingSecret;
            if (requiresSecretOnChange && !hasNewSecret)
                return FailProvider(400, "secret_required_on_client_change", "修改 ClientId 时必须同时提交新的 ClientSecret。");
        }
        if (hasNewSecret)
            entity.ClientSecretProtected = protector.Protect(entity.Id, request.ClientSecret!);

        var secretStatus = protector.TryUnprotect(entity.Id, entity.ClientSecretProtected).Status;
        var allBindings = await db.OwnerExternalIdentities.AsNoTracking()
            .Select(b => new { b.Issuer, b.OriginKind }).ToListAsync(ct);
        if (allBindings.Any(b => b.OriginKind == ExternalAuthConstants.OriginHostManaged
            && string.Equals(ExternalAuthConstants.NormalizeIssuer(b.Issuer), entity.NormalizedIssuer, StringComparison.Ordinal)))
            return FailProvider(409, "issuer_conflict", "该 Issuer 已被环境变量托管的身份绑定占用，不能修改或启用同名数据库提供商。");
        var hasBinding = allBindings.Any(b => b.OriginKind == ExternalAuthConstants.OriginDatabase
            && string.Equals(ExternalAuthConstants.NormalizeIssuer(b.Issuer), entity.NormalizedIssuer, StringComparison.Ordinal));
        var hasPreauth = allowedSubject is not null || allowedEmail is not null;

        if (request.Enabled)
        {
            if (entity.Kind is ExternalAuthConstants.KindGoogle or ExternalAuthConstants.KindGitHub && secretStatus != SecretStatus.Ok)
                return FailProvider(400, "secret_required", "Google 与 GitHub 提供商启用前必须具备有效 ClientSecret。");
            if (secretStatus == SecretStatus.NeedsReentry)
                return FailProvider(400, "secret_needs_reentry", "当前密钥无法解密，请重新录入后再启用。");
            if (!hasBinding && !hasPreauth)
                return FailProvider(400, "binding_or_preauth_required", "启用提供商前必须先绑定账号或配置预授权规则。");
        }

        var oldVersion = entity.Version;
        var now = clock.GetUtcNow();
        entity.GitHubAppType = gitHubAppType;
        entity.DisplayName = displayName;
        entity.ClientId = clientId;
        entity.Scopes = scopes;
        entity.AllowedOwnerSubject = allowedSubject;
        entity.AllowedOwnerEmail = allowedEmail;
        entity.AllowedGoogleHostedDomain = allowedHd;
        entity.GoogleSelectAccount = entity.Kind == ExternalAuthConstants.KindGoogle ? (request.GoogleSelectAccount ?? entity.GoogleSelectAccount) : false;
        entity.GitHubSelectAccount = entity.Kind == ExternalAuthConstants.KindGitHub ? (request.GitHubSelectAccount ?? entity.GitHubSelectAccount) : false;
        entity.DisplayOrder = request.DisplayOrder ?? entity.DisplayOrder;
        entity.Enabled = request.Enabled;
        entity.Version = oldVersion + 1;
        entity.UpdatedAt = now;

        if (!request.Enabled || clientIdChanged)
            await ExpireDeviceLoginRequestsAsync(entity.Id, entity.NormalizedIssuer, null, ct);

        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            var latestVersion = await db.ExternalAuthProviders.AsNoTracking()
                .Where(p => p.Id == id).Select(p => (int?)p.Version).SingleOrDefaultAsync(ct);
            return ExternalAuthOpResult<ExternalAuthProviderDto>.Fail(409, "version_conflict", "配置已被其他窗口修改，请刷新后重试。", currentVersion: latestVersion);
        }

        oidcAdapter.Evict(entity.Id, oldVersion, entity.Authority);
        resolver.ClearRequestCache();
        configState.Invalidate();

        var refreshed = (await resolver.ResolveAsync(ct)).AllProviders.Single(p => p.Id == entity.Id);
        return ExternalAuthOpResult<ExternalAuthProviderDto>.Success(
            ToDto(refreshed, urls.Origin, entity.CreatedAt, entity.UpdatedAt));
    }

    internal async Task<ExternalAuthOpResult<bool>> DeleteProviderAsync(
        Guid id,
        ExternalAuthDeleteOptions options,
        CancellationToken ct)
    {
        if (options.InvalidDeleteBinding)
            return ExternalAuthOpResult<bool>.Fail(400, "invalid_query", "deleteBinding 参数必须为 true 或 false。");
        if (!options.HasVersion || options.InvalidVersion)
            return ExternalAuthOpResult<bool>.Fail(400, "version_required", "删除提供商必须提供正整数 version 参数。");
        var resolvedPrecheck = await resolver.ResolveAsync(ct);
        if (resolvedPrecheck.DisableDbExternalAuth)
            return ExternalAuthOpResult<bool>.Fail(409, "db_external_auth_disabled", "当前已通过 CAIRN_DISABLE_DB_EXTERNAL_AUTH 应急禁用数据库外部认证配置。");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Strict lock order: local_owner -> external_auth_providers -> owner_external_identities
        _ = await db.Owners.FromSqlInterpolated(
            $"""SELECT * FROM local_owner WHERE "Id" = {LocalOwner.OwnerId} FOR UPDATE""").SingleAsync(ct);
        var entity = await db.ExternalAuthProviders.FromSqlInterpolated(
            $"""SELECT * FROM external_auth_providers WHERE "Id" = {id} FOR UPDATE""").SingleOrDefaultAsync(ct);
        if (entity is null)
            return ExternalAuthOpResult<bool>.Fail(404, "not_found", "未找到指定的提供商。");
        if (entity.Version != options.Version)
            return ExternalAuthOpResult<bool>.Fail(409, "version_conflict", "配置已被其他窗口修改，请刷新后重试。", currentVersion: entity.Version);

        await ExpireDeviceLoginRequestsAsync(entity.Id, entity.NormalizedIssuer, null, ct);
        if (options.DeleteBinding)
        {
            var dbBindings = await db.OwnerExternalIdentities.FromSqlInterpolated(
                $"""SELECT * FROM owner_external_identities WHERE "OriginKind" = {ExternalAuthConstants.OriginDatabase} FOR UPDATE""").ToListAsync(ct);
            var toDelete = dbBindings.Where(b =>
                b.ProviderId == id
                || string.Equals(ExternalAuthConstants.NormalizeIssuer(b.Issuer), entity.NormalizedIssuer, StringComparison.Ordinal)).ToList();
            if (toDelete.Count > 0)
                db.OwnerExternalIdentities.RemoveRange(toDelete);
        }

        db.ExternalAuthProviders.Remove(entity);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        oidcAdapter.Evict(entity.Id, entity.Version, entity.Authority);
        resolver.ClearRequestCache();
        configState.Invalidate();
        return ExternalAuthOpResult<bool>.Success(true, StatusCodes.Status204NoContent);
    }

    internal async Task<ExternalAuthOpResult<ExternalProviderTestResult>> TestProviderAsync(Guid id, CancellationToken ct)
    {
        var resolved = await resolver.ResolveAsync(ct);
        if (resolved.DisableDbExternalAuth)
            return ExternalAuthOpResult<ExternalProviderTestResult>.Fail(409, "db_external_auth_disabled", "当前已通过 CAIRN_DISABLE_DB_EXTERNAL_AUTH 应急禁用数据库外部认证配置。");
        var provider = resolved.AllProviders.FirstOrDefault(p => p.Id == id && !p.HostManaged);
        if (provider is null)
            return ExternalAuthOpResult<ExternalProviderTestResult>.Fail(404, "not_found", "未找到指定的提供商。");

        oidcAdapter.Evict(provider.Id, provider.Version, provider.Authority);
        var adapter = provider.Kind == ExternalAuthConstants.KindGitHub
            ? (IExternalAuthAdapter)gitHubAdapter
            : oidcAdapter;
        var result = await adapter.TestConfigurationAsync(provider, ct);
        return ExternalAuthOpResult<ExternalProviderTestResult>.Success(result);
    }

    private Task ExpireDeviceLoginRequestsAsync(
        Guid? providerId,
        string? normalizedIssuer,
        Guid? identityId,
        CancellationToken ct) =>
        db.DeviceLoginRequests
            .Where(r =>
                (r.Status == ExternalAuthConstants.DeviceStatusVerified || r.Status == ExternalAuthConstants.DeviceStatusApproved)
                && r.VerifiedProviderSlug != ExternalAuthConstants.LegacyEnvSlug
                && ((providerId != null && r.VerifiedProviderId == providerId)
                    || (normalizedIssuer != null && r.VerifiedProviderId != null && r.VerifiedIssuer == normalizedIssuer)
                    || (identityId != null && r.VerifiedExternalIdentityId == identityId)))
            .ExecuteUpdateAsync(set => set
                .SetProperty(r => r.Status, ExternalAuthConstants.DeviceStatusExpired)
                .SetProperty(r => r.ExchangeCodeHash, (string?)null)
                .SetProperty(r => r.CodeExpiresAt, (DateTimeOffset?)null)
                .SetProperty(r => r.PageTokenHash, (string?)null)
                .SetProperty(r => r.Version, r => r.Version + 1), ct);

    internal async Task<ExternalAuthOpResult<object>> StartBindAsync(
        Guid id,
        Guid sessionId,
        HttpContext http,
        CancellationToken ct)
    {
        var canonicalOrigin = urls.Origin;
        var requestOrigin = http.Request.Headers.Origin.ToString();
        if (string.IsNullOrEmpty(canonicalOrigin) || !string.Equals(requestOrigin, canonicalOrigin, StringComparison.Ordinal))
            return ExternalAuthOpResult<object>.Fail(409, "canonical_origin_required", "主动绑定必须在规范管理域名（CanonicalOrigin）下发起。", canonicalOrigin: canonicalOrigin);

        var resolved = await resolver.ResolveAsync(ct);
        if (resolved.DisableDbExternalAuth)
            return ExternalAuthOpResult<object>.Fail(409, "db_external_auth_disabled", "当前已通过 CAIRN_DISABLE_DB_EXTERNAL_AUTH 应急禁用数据库外部认证配置。");
        var provider = resolved.AllProviders.FirstOrDefault(p => p.Id == id && !p.HostManaged);
        if (provider is null)
            return ExternalAuthOpResult<object>.Fail(404, "not_found", "未找到指定的提供商。");
        if (provider.CollidesWithHostManaged
            || resolved.Bindings.Any(b => b.OriginKind == ExternalAuthConstants.OriginHostManaged
                && string.Equals(ExternalAuthConstants.NormalizeIssuer(b.Issuer), provider.NormalizedIssuer, StringComparison.Ordinal)))
            return ExternalAuthOpResult<object>.Fail(409, "issuer_conflict", "该 Issuer 已被环境变量托管的登录方式占用，无法发起数据库绑定。");
        if (!provider.SecretUsable)
            return ExternalAuthOpResult<object>.Fail(400, "secret_required", "该提供商密钥不可用，请先重新录入密钥。");
        if (provider.IsBound)
            return ExternalAuthOpResult<object>.Fail(409, "already_bound", "该提供商的 Issuer 已绑定外部身份，请先解绑。");

        var owner = await db.Owners.AsNoTracking().SingleAsync(ct);
        var redirectUri = canonicalOrigin + OidcRequest.ProviderCallbackPath(provider.Slug);
        var transaction = txCookie.Create(
            provider,
            redirectUri,
            "/settings?tab=auth",
            OidcTransaction.PurposeBind,
            legacyCookie: false,
            bindSessionId: sessionId,
            bindAuthVersion: owner.AuthVersion);

        var adapter = provider.Kind == ExternalAuthConstants.KindGitHub
            ? (IExternalAuthAdapter)gitHubAdapter
            : oidcAdapter;
        try
        {
            var authorizeUrl = await adapter.BuildAuthorizeUrlAsync(
                provider, redirectUri, transaction.State, transaction.Nonce, transaction.CodeVerifier, ct);
            txCookie.Write(http, provider, transaction);
            return ExternalAuthOpResult<object>.Success(new { authorizeUrl });
        }
        catch (OidcProviderUnavailable)
        {
            return ExternalAuthOpResult<object>.Fail(503, "provider_unavailable", "无法连接外部身份提供商。");
        }
    }

    internal async Task<ExternalAuthOpResult<CompleteBindResponse>> CompleteBindAsync(
        Guid sessionId,
        string? rawBindToken,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rawBindToken) || !PairingCodes.IsSecret(rawBindToken))
            return ExternalAuthOpResult<CompleteBindResponse>.Fail(400, "bind_ticket_missing", "缺少有效的绑定票据。");
        var resolvedPrecheck = await resolver.ResolveAsync(ct);
        if (resolvedPrecheck.DisableDbExternalAuth)
            return ExternalAuthOpResult<CompleteBindResponse>.Fail(409, "db_external_auth_disabled", "当前已通过 CAIRN_DISABLE_DB_EXTERNAL_AUTH 应急禁用数据库外部认证配置。");

        var tokenHash = PairingCodes.Hash(rawBindToken);
        var peek = await db.PendingExternalBinds.AsNoTracking()
            .Where(t => t.TokenHash == tokenHash)
            .Select(t => new { t.Id, t.ProviderId, t.Issuer })
            .SingleOrDefaultAsync(ct);
        if (peek is null)
            return ExternalAuthOpResult<CompleteBindResponse>.Fail(400, "bind_ticket_invalid", "绑定票据无效或已过期。");

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // Strict lock ordering: local_owner -> external_auth_providers -> owner_external_identities -> pending_external_binds -> web_sessions
        var owner = await db.Owners.FromSqlInterpolated(
            $"""SELECT * FROM local_owner WHERE "Id" = {LocalOwner.OwnerId} FOR UPDATE""").SingleAsync(ct);

        var provider = await db.ExternalAuthProviders.FromSqlInterpolated(
            $"""SELECT * FROM external_auth_providers WHERE "Id" = {peek.ProviderId} FOR UPDATE""").SingleOrDefaultAsync(ct);

        var allBindings = await db.OwnerExternalIdentities.FromSqlRaw(
            """SELECT * FROM owner_external_identities ORDER BY "Id" FOR UPDATE""").ToListAsync(ct);

        var ticket = await db.PendingExternalBinds.FromSqlInterpolated(
            $"""SELECT * FROM pending_external_binds WHERE "Id" = {peek.Id} FOR UPDATE""").SingleOrDefaultAsync(ct);

        var session = await db.WebSessions.FromSqlInterpolated(
            $"""SELECT * FROM web_sessions WHERE "Id" = {sessionId} FOR UPDATE""").SingleOrDefaultAsync(ct);

        var now = clock.GetUtcNow();
        if (ticket is null || ticket.ConsumedAt is not null || ticket.ExpiresAt <= now)
            return ExternalAuthOpResult<CompleteBindResponse>.Fail(400, "bind_ticket_expired", "绑定票据已过期或已使用。");

        var matchesSession = CryptographicOperations.FixedTimeEquals(
            ticket.BindSessionId.ToByteArray(),
            sessionId.ToByteArray());
        if (!matchesSession)
            return ExternalAuthOpResult<CompleteBindResponse>.Fail(403, "bind_session_mismatch", "绑定请求与当前浏览器会话不匹配。");

        var activeSession = session is not null
            && session.UserId == LocalOwner.OwnerId
            && session.RevokedAt is null
            && session.ExpiresAt > now
            && session.AuthVersion == owner.AuthVersion;
        if (!activeSession || ticket.BindAuthVersion != owner.AuthVersion)
            return ExternalAuthOpResult<CompleteBindResponse>.Fail(403, "bind_session_invalid", "当前浏览器会话已失效，请重新登录。");

        if (provider is null || provider.Version != ticket.ProviderVersion)
            return ExternalAuthOpResult<CompleteBindResponse>.Fail(409, "provider_version_changed", "提供商配置已变更，请重新发起绑定。");

        var normalizedTicketIssuer = ExternalAuthConstants.NormalizeIssuer(ticket.Issuer);
        if (resolvedPrecheck.AllProviders.Any(p => p.HostManaged && string.Equals(p.NormalizedIssuer, provider.NormalizedIssuer, StringComparison.Ordinal))
            || allBindings.Any(b => b.OriginKind == ExternalAuthConstants.OriginHostManaged
                && (string.Equals(ExternalAuthConstants.NormalizeIssuer(b.Issuer), provider.NormalizedIssuer, StringComparison.Ordinal)
                    || string.Equals(ExternalAuthConstants.NormalizeIssuer(b.Issuer), normalizedTicketIssuer, StringComparison.Ordinal))))
            return ExternalAuthOpResult<CompleteBindResponse>.Fail(409, "issuer_conflict", "该 Issuer 已被环境变量托管的登录方式占用，无法完成数据库绑定。");

        if (allBindings.Any(b =>
            string.Equals(b.Issuer, ticket.Issuer, StringComparison.Ordinal)
            || string.Equals(ExternalAuthConstants.NormalizeIssuer(b.Issuer), normalizedTicketIssuer, StringComparison.Ordinal)
            || string.Equals(ExternalAuthConstants.NormalizeIssuer(b.Issuer), provider.NormalizedIssuer, StringComparison.Ordinal)))
            return ExternalAuthOpResult<CompleteBindResponse>.Fail(409, "already_bound", "该 Issuer 已绑定外部身份，请先解绑。");

        ticket.ConsumedAt = now;
        var binding = new OwnerExternalIdentity
        {
            Id = Guid.NewGuid(),
            OwnerId = LocalOwner.OwnerId,
            ProviderId = provider.Id,
            OriginKind = ExternalAuthConstants.OriginDatabase,
            ProviderKind = ticket.ProviderKind,
            Issuer = ticket.Issuer,
            Subject = ticket.Subject,
            ExternalEmail = ticket.ExternalEmail,
            ExternalLogin = ticket.ExternalLogin,
            DisplayName = ticket.DisplayName,
            BoundAt = now,
            LastLoginAt = now
        };
        db.OwnerExternalIdentities.Add(binding);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        resolver.ClearRequestCache();
        configState.Invalidate();
        return ExternalAuthOpResult<CompleteBindResponse>.Success(new CompleteBindResponse(ToDto(binding)));
    }

    internal async Task<(ExternalAuthOpResult<bool> Result, bool CurrentSessionRevoked)> DeleteBindingAsync(
        Guid id,
        Guid currentSessionId,
        ExternalAuthDeleteOptions options,
        CancellationToken ct)
    {
        if (options.InvalidRevokeSessions)
            return (ExternalAuthOpResult<bool>.Fail(400, "invalid_query", "revokeSessions 参数必须为 true 或 false。"), false);
        var resolvedPrecheck = await resolver.ResolveAsync(ct);
        if (resolvedPrecheck.DisableDbExternalAuth)
            return (ExternalAuthOpResult<bool>.Fail(409, "db_external_auth_disabled", "当前已通过 CAIRN_DISABLE_DB_EXTERNAL_AUTH 应急禁用数据库外部认证配置。"), false);

        var peek = await db.OwnerExternalIdentities.AsNoTracking()
            .Where(b => b.Id == id)
            .Select(b => new { b.Id, b.ProviderId, b.OriginKind, b.Issuer })
            .SingleOrDefaultAsync(ct);
        if (peek is null)
            return (ExternalAuthOpResult<bool>.Fail(404, "not_found", "未找到指定的外部身份绑定。"), false);

        using var gate = options.RevokeSessions ? await runtime.EnterAsync(ct) : null;
        List<Guid> affected = [];
        var normalizedIssuer = ExternalAuthConstants.NormalizeIssuer(peek.Issuer);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Lock ordering: local_owner -> external_auth_providers -> owner_external_identities
        _ = await db.Owners.FromSqlInterpolated(
            $"""SELECT * FROM local_owner WHERE "Id" = {LocalOwner.OwnerId} FOR UPDATE""").SingleAsync(ct);

        ExternalAuthProvider? provider = null;
        if (peek.ProviderId is { } providerId)
        {
            provider = await db.ExternalAuthProviders.FromSqlInterpolated(
                $"""SELECT * FROM external_auth_providers WHERE "Id" = {providerId} OR "NormalizedIssuer" = {normalizedIssuer} FOR UPDATE""").FirstOrDefaultAsync(ct);
        }
        else if (peek.OriginKind == ExternalAuthConstants.OriginDatabase)
        {
            provider = await db.ExternalAuthProviders.FromSqlInterpolated(
                $"""SELECT * FROM external_auth_providers WHERE "NormalizedIssuer" = {normalizedIssuer} FOR UPDATE""").SingleOrDefaultAsync(ct);
        }

        var binding = await db.OwnerExternalIdentities.FromSqlInterpolated(
            $"""SELECT * FROM owner_external_identities WHERE "Id" = {id} FOR UPDATE""").SingleOrDefaultAsync(ct);
        if (binding is null)
            return (ExternalAuthOpResult<bool>.Fail(404, "not_found", "未找到指定的外部身份绑定。"), false);
        if (binding.OriginKind == ExternalAuthConstants.OriginHostManaged)
            return (ExternalAuthOpResult<bool>.Fail(409, "host_managed", "环境变量托管的身份绑定不可通过 Web 界面解绑。"), false);

        // Guard against concurrent delete+recreate swapping ProviderId between peek and lock.
        if (provider is null && binding.ProviderId is { } currentProviderId)
        {
            provider = await db.ExternalAuthProviders.FromSqlInterpolated(
                $"""SELECT * FROM external_auth_providers WHERE "Id" = {currentProviderId} OR "NormalizedIssuer" = {normalizedIssuer} FOR UPDATE""").FirstOrDefaultAsync(ct);
        }

        await ExpireDeviceLoginRequestsAsync(provider?.Id ?? binding.ProviderId, normalizedIssuer, binding.Id, ct);

        var oldProviderVersion = provider?.Version;
        if (provider is not null)
        {
            provider.AllowedOwnerSubject = null;
            provider.AllowedOwnerEmail = null;
            provider.AllowedGoogleHostedDomain = null;
            provider.Enabled = false;
            provider.Version += 1;
            provider.UpdatedAt = clock.GetUtcNow();
        }

        var currentRevoked = false;
        if (options.RevokeSessions)
        {
            var now = clock.GetUtcNow();
            var bindingIssuer = binding.Issuer;
            affected = await db.WebSessions.AsNoTracking().Where(s => s.RevokedAt == null
                && (s.ExternalIdentityId == id || s.AuthIssuer == bindingIssuer)).Select(s => s.Id).ToListAsync(ct);
            currentRevoked = affected.Contains(currentSessionId);
            await db.Set<Vault.ConsumerGrant>().Where(g => !g.Revoked && affected.Contains(g.SessionId))
                .ExecuteUpdateAsync(s => s.SetProperty(g => g.Revoked, true), ct);
            await db.WebSessions
                .Where(s => s.RevokedAt == null && (s.ExternalIdentityId == id || s.AuthIssuer == bindingIssuer))
                .ExecuteUpdateAsync(set => set.SetProperty(s => s.RevokedAt, now), ct);
        }

        db.OwnerExternalIdentities.Remove(binding);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        foreach (var session in affected) runtime.Cancel(session: session);
        if (provider is not null && oldProviderVersion is { } ver)
            oidcAdapter.Evict(provider.Id, ver, provider.Authority);
        resolver.ClearRequestCache();
        configState.Invalidate();
        return (ExternalAuthOpResult<bool>.Success(true, StatusCodes.Status204NoContent), currentRevoked);
    }

    private static bool ValidatePreauth(
        string kind,
        string scopes,
        string? allowedSubject,
        string? allowedEmail,
        out string? error)
    {
        error = null;
        if (allowedSubject is { Length: > 255 })
        {
            error = "AllowedOwnerSubject 长度不能超过 255 个字符。";
            return false;
        }
        if (allowedEmail is { Length: > 320 })
        {
            error = "AllowedOwnerEmail 长度不能超过 320 个字符。";
            return false;
        }
        if (kind == ExternalAuthConstants.KindGitHub && allowedSubject is not null)
        {
            if (!long.TryParse(allowedSubject, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var ghId) || ghId <= 0)
            {
                error = "GitHub 预授权 AllowedOwnerSubject 必须是正整数用户 ID。";
                return false;
            }
        }
        if (kind != ExternalAuthConstants.KindGitHub)
        {
            var scopeList = scopes.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (!scopeList.Contains("openid", StringComparer.Ordinal))
            {
                error = "OIDC Scopes 必须包含 openid。";
                return false;
            }
            if (allowedEmail is not null && !scopeList.Contains("email", StringComparer.Ordinal))
            {
                error = "配置 AllowedOwnerEmail 时 Scopes 必须包含 email。";
                return false;
            }
        }
        return true;
    }

    private static string NormalizeScopes(string? raw, string defaultScopes)
    {
        if (string.IsNullOrWhiteSpace(raw)) return defaultScopes;
        return string.Join(' ', raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static string? NonBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static ExternalAuthOpResult<ExternalAuthProviderDto> FailProvider(int status, string error, string message) =>
        ExternalAuthOpResult<ExternalAuthProviderDto>.Fail(status, error, message);

    private static OwnerExternalIdentityDto ToDto(OwnerExternalIdentity b) => new(
        b.Id, b.ProviderId, b.OriginKind, b.ProviderKind, b.Issuer, b.Subject,
        b.ExternalEmail, b.ExternalLogin, b.DisplayName, b.BoundAt, b.LastLoginAt);

    private static ExternalAuthProviderDto ToDto(
        ResolvedExternalProvider p,
        string origin,
        DateTimeOffset? createdAt,
        DateTimeOffset? updatedAt)
    {
        var callbackPath = p.HostManaged
            ? OidcRequest.CallbackPath
            : OidcRequest.ProviderCallbackPath(p.Slug);
        return new ExternalAuthProviderDto(
            Id: p.Id,
            Slug: p.Slug,
            Kind: p.Kind,
            GitHubAppType: p.GitHubAppType,
            DisplayName: p.DisplayName,
            Enabled: p.Enabled,
            HostManaged: p.HostManaged,
            Authority: p.Authority,
            NormalizedIssuer: p.NormalizedIssuer,
            ClientId: p.ClientId,
            HasSecret: p.SecretStatus == SecretStatus.Ok,
            SecretNeedsReentry: p.SecretStatus == SecretStatus.NeedsReentry,
            Scopes: p.Scopes,
            AllowedOwnerSubject: p.AllowedOwnerSubject,
            AllowedOwnerEmail: p.AllowedOwnerEmail,
            AllowedGoogleHostedDomain: p.AllowedGoogleHostedDomain,
            GoogleSelectAccount: p.GoogleSelectAccount,
            GitHubSelectAccount: p.GitHubSelectAccount,
            DisplayOrder: p.DisplayOrder,
            Version: p.Version,
            ReadyToEnable: p.ReadyToEnable,
            IsBound: p.IsBound,
            CallbackUri: string.IsNullOrEmpty(origin) ? callbackPath : origin + callbackPath,
            Binding: p.Binding is null ? null : ToDto(p.Binding),
            CreatedAt: createdAt,
            UpdatedAt: updatedAt);
    }
}
