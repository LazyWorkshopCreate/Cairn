using Cairn.Server.Data;
using Cairn.Server.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Identity;

[ApiController, Route(OidcRequest.Path), PublicSurface, EnableRateLimiting("auth")]
public sealed class OidcAuthController(
    CairnDbContext db,
    WebSessionIssuer sessions,
    CanonicalUrlBuilder urls,
    CanonicalOriginResolver origins,
    TimeProvider clock) : ControllerBase
{
    private ExternalAuthConfigurationResolver Resolver =>
        HttpContext.RequestServices.GetRequiredService<ExternalAuthConfigurationResolver>();
    private OidcTransactionCookie TransactionCookie =>
        HttpContext.RequestServices.GetRequiredService<OidcTransactionCookie>();
    private OidcExternalAuthAdapter OidcAdapter =>
        HttpContext.RequestServices.GetRequiredService<OidcExternalAuthAdapter>();
    private GitHubExternalAuthAdapter GitHubAdapter =>
        HttpContext.RequestServices.GetRequiredService<GitHubExternalAuthAdapter>();

    private IExternalAuthAdapter AdapterFor(ResolvedExternalProvider provider) =>
        provider.Kind == ExternalAuthConstants.KindGitHub ? GitHubAdapter : OidcAdapter;

    [HttpGet("login")]
    public async Task<IActionResult> Login(CancellationToken ct)
    {
        SetResponseHeaders();
        var config = await Resolver.ResolveAsync(ct);
        var provider = config.AllProviders.FirstOrDefault(p => p.HostManaged && p.Slug == ExternalAuthConstants.LegacyEnvSlug);
        if (provider is null) return NotFound();

        var requestOrigin = origins.ForRequest(Request);
        var canonicalOrigin = urls.Origin;
        if (requestOrigin is null || canonicalOrigin.Length == 0) return Denied();
        var redirectUri = canonicalOrigin + OidcRequest.CallbackPath;
        var returnTo = HttpContext.Features.Get<OidcRequest>()?.ReturnTo;
        if (!string.Equals(requestOrigin, canonicalOrigin, StringComparison.Ordinal))
        {
            var loginUrl = canonicalOrigin + OidcRequest.LoginPath;
            var path = OidcTransactionCookie.LocalReturnPath(redirectUri, returnTo);
            return RedirectWithoutLogging(path == "/" ? loginUrl : QueryHelpers.AddQueryString(loginUrl, "returnTo", path));
        }

        var transaction = TransactionCookie.Create(provider, redirectUri, returnTo, legacyCookie: true);
        try
        {
            var location = await AdapterFor(provider).BuildAuthorizeUrlAsync(
                provider, redirectUri, transaction.State, transaction.Nonce, transaction.CodeVerifier, ct);
            TransactionCookie.Write(HttpContext, provider, transaction);
            return RedirectWithoutLogging(location);
        }
        catch (OidcProviderUnavailable)
        {
            return LoginError("provider_unavailable");
        }
    }

    [HttpGet("callback")]
    public async Task<IActionResult> Callback(CancellationToken ct)
    {
        SetResponseHeaders();
        var config = await Resolver.ResolveAsync(ct);
        var provider = config.AllProviders.FirstOrDefault(p => p.HostManaged && p.Slug == ExternalAuthConstants.LegacyEnvSlug);
        if (provider is null) return NotFound();
        if (RedirectUri(OidcRequest.CallbackPath) is not { } redirectUri) return Denied();

        var request = HttpContext.Features.Get<OidcRequest>();
        if (request?.ProviderError == true) return LoginError("provider_error");
        if (request is not { Code: { } code, State: { } state }) return LoginError("invalid_callback");
        if (TransactionCookie.Read(Request, provider, state, redirectUri, allowLegacyV1Fallback: true) is not { } transaction)
            return Denied();
        if (string.Equals(transaction.Purpose, OidcTransaction.PurposeDeviceLogin, StringComparison.Ordinal))
            return await HandleDeviceLoginCallbackAsync(provider, transaction, redirectUri, code, request.Issuer, ct);
        if (!string.Equals(transaction.Purpose, OidcTransaction.PurposeLogin, StringComparison.Ordinal))
            return Denied();

        ExternalOwnerIdentity? identity;
        try
        {
            identity = await AdapterFor(provider).ExchangeAndVerifyAsync(
                provider, redirectUri, new(code, request.Issuer), transaction.Nonce, transaction.CodeVerifier, ct);
        }
        catch (OidcProviderUnavailable)
        {
            return LoginError("provider_unavailable");
        }
        if (identity is null) return Denied();

        var now = clock.GetUtcNow();
        await using var binding = await db.Database.BeginTransactionAsync(ct);
        var owner = await LockOwnerAsync(ct);

        // Preserve S7 legacy host-managed locking rules: changing issuer is rejected even if subject matches.
        if (owner.OidcIssuer is not null || owner.OidcSubject is not null)
        {
            if (!string.Equals(owner.OidcIssuer, identity.Issuer, StringComparison.Ordinal)
                || !string.Equals(owner.OidcSubject, identity.Subject, StringComparison.Ordinal))
                return Denied();
        }
        else
        {
            if (!ExternalAuthIdentityMatcher.MatchesPreauthorization(provider, identity))
                return Denied();
            owner.OidcIssuer = identity.Issuer;
            owner.OidcSubject = identity.Subject;
        }

        // Dual-write host_managed identity row inside the same transaction (lock owner_external_identities FOR UPDATE).
        var existing = await db.OwnerExternalIdentities.FromSqlInterpolated(
            $"""SELECT * FROM owner_external_identities WHERE "Issuer" = {identity.Issuer} FOR UPDATE""").SingleOrDefaultAsync(ct);
        if (existing is not null)
        {
            if (existing.OriginKind != ExternalAuthConstants.OriginHostManaged
                || !ExternalAuthIdentityMatcher.MatchesBoundIdentity(existing, identity))
                return Denied();
            existing.LastLoginAt = now;
        }
        else
        {
            existing = new OwnerExternalIdentity
            {
                Id = ExternalAuthConstants.LegacyBackfillIdentityId,
                OwnerId = LocalOwner.OwnerId,
                ProviderId = null,
                OriginKind = ExternalAuthConstants.OriginHostManaged,
                ProviderKind = provider.Kind,
                Issuer = identity.Issuer,
                Subject = identity.Subject,
                ExternalEmail = identity.Email,
                ExternalLogin = identity.ExternalLogin,
                DisplayName = identity.DisplayName,
                BoundAt = now,
                LastLoginAt = now
            };
            // Avoid PK collision if a different legacy row already took the well-known backfill ID.
            if (await db.OwnerExternalIdentities.AnyAsync(row => row.Id == existing.Id, ct))
                existing.Id = Guid.NewGuid();
            db.OwnerExternalIdentities.Add(existing);
        }

        var (session, secret) = await sessions.CreateAsync(
            owner,
            "oidc",
            Request.Headers.UserAgent,
            ct,
            externalIdentityId: existing.Id,
            authIssuer: identity.Issuer,
            authProviderSlug: provider.Slug,
            authProviderDisplayName: provider.DisplayName);
        await binding.CommitAsync(ct);
        await sessions.WriteCookiesAsync(HttpContext, session, secret);
        return RedirectWithoutLogging(transaction.ReturnTo);
    }

    [HttpGet("providers/{slug}/login")]
    public async Task<IActionResult> ProviderLogin(string slug, CancellationToken ct)
    {
        SetResponseHeaders();
        if (!ExternalAuthConstants.IsValidSlug(slug) || slug == ExternalAuthConstants.LegacyEnvSlug)
            return NotFound();

        var config = await Resolver.ResolveAsync(ct);
        var provider = config.AllProviders.FirstOrDefault(p => !p.HostManaged && p.Slug == slug);
        if (provider is null) return NotFound();
        if (!provider.IsPubliclyVisible) return LoginError("provider_disabled");

        var requestOrigin = origins.ForRequest(Request);
        var canonicalOrigin = urls.Origin;
        if (requestOrigin is null || canonicalOrigin.Length == 0) return Denied();

        var callbackPath = OidcRequest.ProviderCallbackPath(slug);
        var redirectUri = canonicalOrigin + callbackPath;
        var returnTo = HttpContext.Features.Get<OidcRequest>()?.ReturnTo;
        if (!string.Equals(requestOrigin, canonicalOrigin, StringComparison.Ordinal))
        {
            var loginUrl = canonicalOrigin + OidcRequest.ProviderLoginPath(slug);
            var path = OidcTransactionCookie.LocalReturnPath(redirectUri, returnTo);
            return RedirectWithoutLogging(path == "/" ? loginUrl : QueryHelpers.AddQueryString(loginUrl, "returnTo", path));
        }

        var transaction = TransactionCookie.Create(provider, redirectUri, returnTo, OidcTransaction.PurposeLogin, legacyCookie: false);
        try
        {
            var location = await AdapterFor(provider).BuildAuthorizeUrlAsync(
                provider, redirectUri, transaction.State, transaction.Nonce, transaction.CodeVerifier, ct);
            TransactionCookie.Write(HttpContext, provider, transaction);
            return RedirectWithoutLogging(location);
        }
        catch (OidcProviderUnavailable)
        {
            return LoginError("provider_unavailable");
        }
    }

    [HttpGet("providers/{slug}/callback")]
    public async Task<IActionResult> ProviderCallback(string slug, CancellationToken ct)
    {
        SetResponseHeaders();
        if (!ExternalAuthConstants.IsValidSlug(slug) || slug == ExternalAuthConstants.LegacyEnvSlug)
            return NotFound();

        var config = await Resolver.ResolveAsync(ct);
        var provider = config.AllProviders.FirstOrDefault(p => !p.HostManaged && p.Slug == slug);
        if (provider is null || provider.Id is null) return NotFound();

        var callbackPath = OidcRequest.ProviderCallbackPath(slug);
        if (RedirectUri(callbackPath) is not { } redirectUri) return Denied();

        var request = HttpContext.Features.Get<OidcRequest>();
        if (request?.State is { } errorState && request.ProviderError)
        {
            var errorTx = TransactionCookie.Read(Request, provider, errorState, redirectUri, allowLegacyV1Fallback: false);
            return errorTx?.Purpose == OidcTransaction.PurposeBind
                ? BindError("provider_error")
                : LoginError("provider_error");
        }
        if (request?.ProviderError == true) return LoginError("provider_error");
        if (request is not { Code: { } code, State: { } state }) return LoginError("invalid_callback");

        // Multi-provider routes strictly require v2 per-transaction cookies (never fall back to legacy v1).
        var transaction = TransactionCookie.Read(Request, provider, state, redirectUri, allowLegacyV1Fallback: false);
        if (transaction is null) return Denied();

        return transaction.Purpose switch
        {
            OidcTransaction.PurposeLogin => await HandleProviderLoginCallbackAsync(provider, transaction, redirectUri, code, request.Issuer, ct),
            OidcTransaction.PurposeBind => await HandleProviderBindCallbackAsync(provider, transaction, redirectUri, code, request.Issuer, ct),
            OidcTransaction.PurposeDeviceLogin => await HandleDeviceLoginCallbackAsync(provider, transaction, redirectUri, code, request.Issuer, ct),
            _ => Denied()
        };
    }

    private async Task<IActionResult> HandleProviderLoginCallbackAsync(
        ResolvedExternalProvider provider,
        OidcTransaction transaction,
        string redirectUri,
        string code,
        string? responseIssuer,
        CancellationToken ct)
    {
        if (!provider.IsPubliclyVisible) return LoginError("provider_disabled");
        if (provider.Id is not { } providerId || transaction.ProviderVersion != provider.Version)
            return LoginError("invalid_callback");

        ExternalOwnerIdentity? identity;
        try
        {
            identity = await AdapterFor(provider).ExchangeAndVerifyAsync(
                provider, redirectUri, new(code, responseIssuer), transaction.Nonce, transaction.CodeVerifier, ct);
        }
        catch (OidcProviderUnavailable)
        {
            return LoginError("provider_unavailable");
        }
        if (identity is null) return Denied();

        var now = clock.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Strict lock order: local_owner -> external_auth_providers -> owner_external_identities
        var owner = await LockOwnerAsync(ct);
        var dbProvider = await db.ExternalAuthProviders.FromSqlInterpolated(
            $"""SELECT * FROM external_auth_providers WHERE "Id" = {providerId} FOR UPDATE""").SingleOrDefaultAsync(ct);
        if (dbProvider is null || !dbProvider.Enabled || dbProvider.Version != transaction.ProviderVersion)
            return LoginError("provider_disabled");

        // Database-managed providers NEVER mutate legacy local_owner.(OidcIssuer, OidcSubject) columns.
        var existing = await db.OwnerExternalIdentities.FromSqlInterpolated(
            $"""SELECT * FROM owner_external_identities WHERE "Issuer" = {identity.Issuer} FOR UPDATE""").SingleOrDefaultAsync(ct);
        if (existing is not null)
        {
            if (existing.OriginKind != ExternalAuthConstants.OriginDatabase
                || !ExternalAuthIdentityMatcher.MatchesBoundIdentity(existing, identity))
                return Denied();
            existing.LastLoginAt = now;
            if (!string.IsNullOrEmpty(identity.ExternalLogin)) existing.ExternalLogin = identity.ExternalLogin;
            if (!string.IsNullOrEmpty(identity.DisplayName)) existing.DisplayName = identity.DisplayName;
            if (!string.IsNullOrEmpty(identity.Email) && identity.EmailVerified) existing.ExternalEmail = identity.Email;
        }
        else
        {
            var freshProvider = provider with
            {
                AllowedOwnerSubject = dbProvider.AllowedOwnerSubject,
                AllowedOwnerEmail = dbProvider.AllowedOwnerEmail,
                AllowedGoogleHostedDomain = dbProvider.AllowedGoogleHostedDomain,
                Enabled = dbProvider.Enabled,
                Version = dbProvider.Version
            };
            if (!ExternalAuthIdentityMatcher.MatchesPreauthorization(freshProvider, identity))
                return Denied();
            existing = new OwnerExternalIdentity
            {
                Id = Guid.NewGuid(),
                OwnerId = LocalOwner.OwnerId,
                ProviderId = dbProvider.Id,
                OriginKind = ExternalAuthConstants.OriginDatabase,
                ProviderKind = dbProvider.Kind,
                Issuer = identity.Issuer,
                Subject = identity.Subject,
                ExternalEmail = identity.Email,
                ExternalLogin = identity.ExternalLogin,
                DisplayName = identity.DisplayName,
                BoundAt = now,
                LastLoginAt = now
            };
            db.OwnerExternalIdentities.Add(existing);
        }

        var loginMethod = dbProvider.Kind == ExternalAuthConstants.KindGitHub ? "oauth" : "oidc";
        var (session, secret) = await sessions.CreateAsync(
            owner,
            loginMethod,
            Request.Headers.UserAgent,
            ct,
            externalIdentityId: existing.Id,
            authIssuer: identity.Issuer,
            authProviderSlug: dbProvider.Slug,
            authProviderDisplayName: dbProvider.DisplayName);
        await tx.CommitAsync(ct);
        await sessions.WriteCookiesAsync(HttpContext, session, secret);
        return RedirectWithoutLogging(transaction.ReturnTo);
    }

    private async Task<IActionResult> HandleProviderBindCallbackAsync(
        ResolvedExternalProvider provider,
        OidcTransaction transaction,
        string redirectUri,
        string code,
        string? responseIssuer,
        CancellationToken ct)
    {
        // Two-stage bind callback deliberately does NOT read cross-site cairn_session.
        if (provider.Id is not { } providerId
            || transaction.BindSessionId is not { } bindSessionId
            || transaction.BindAuthVersion is not { } bindAuthVersion
            || transaction.ProviderVersion != provider.Version)
            return BindError("invalid_callback");

        if (!provider.SecretUsable)
            return BindError("provider_disabled");

        ExternalOwnerIdentity? identity;
        try
        {
            identity = await AdapterFor(provider).ExchangeAndVerifyAsync(
                provider, redirectUri, new(code, responseIssuer), transaction.Nonce, transaction.CodeVerifier, ct);
        }
        catch (OidcProviderUnavailable)
        {
            return BindError("provider_unavailable");
        }
        if (identity is null) return BindError("access_denied");

        if (await db.OwnerExternalIdentities.AnyAsync(row => row.Issuer == identity.Issuer, ct))
            return BindError("already_bound");

        var now = clock.GetUtcNow();
        var rawToken = PairingCodes.NewSecret();
        db.PendingExternalBinds.Add(new PendingExternalBind
        {
            Id = Guid.NewGuid(),
            TokenHash = PairingCodes.Hash(rawToken),
            BindSessionId = bindSessionId,
            BindAuthVersion = bindAuthVersion,
            ProviderId = providerId,
            ProviderVersion = provider.Version,
            ProviderKind = provider.Kind,
            Issuer = identity.Issuer,
            Subject = identity.Subject,
            ExternalEmail = identity.Email,
            ExternalLogin = identity.ExternalLogin,
            DisplayName = identity.DisplayName,
            CreatedAt = now,
            ExpiresAt = now.AddSeconds(120)
        });
        await db.SaveChangesAsync(ct);

        TransactionCookie.WriteBindCookie(HttpContext, rawToken);
        return RedirectWithoutLogging("/settings?tab=auth&bind=pending");
    }

    private async Task<IActionResult> HandleDeviceLoginCallbackAsync(
        ResolvedExternalProvider provider,
        OidcTransaction transaction,
        string redirectUri,
        string code,
        string? responseIssuer,
        CancellationToken ct)
    {
        // PurposeDeviceLogin MUST NEVER create a WebSession or write cairn_session/cairn_refresh.
        var deviceCookie = TransactionCookie.ReadDeviceAuthCookie(Request);
        if (deviceCookie is null
            || string.IsNullOrEmpty(transaction.DeviceRequestIdHash)
            || !OidcTransactionCookie.MatchesSecret(
                transaction.DeviceRequestIdHash,
                OidcTransactionCookie.DeviceBindingHash(deviceCookie.RequestId, deviceCookie.BrowserToken)))
            return Denied();

        if (!provider.IsPubliclyVisible)
            return Denied();
        if (!provider.HostManaged && transaction.ProviderVersion != provider.Version)
            return Denied();

        ExternalOwnerIdentity? identity;
        try
        {
            identity = await AdapterFor(provider).ExchangeAndVerifyAsync(
                provider, redirectUri, new(code, responseIssuer), transaction.Nonce, transaction.CodeVerifier, ct);
        }
        catch (OidcProviderUnavailable)
        {
            return Denied();
        }
        if (identity is null) return Denied();

        var now = clock.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // Lock ordering: local_owner -> external_auth_providers -> owner_external_identities -> device_login_requests
        var owner = await LockOwnerAsync(ct);
        ExternalAuthProvider? dbProvider = null;
        if (!provider.HostManaged && provider.Id is { } providerId)
        {
            dbProvider = await db.ExternalAuthProviders.FromSqlInterpolated(
                $"""SELECT * FROM external_auth_providers WHERE "Id" = {providerId} FOR UPDATE""").SingleOrDefaultAsync(ct);
            if (dbProvider is null || !dbProvider.Enabled || dbProvider.Version != transaction.ProviderVersion)
                return Denied();
        }

        var existingIdentity = await db.OwnerExternalIdentities.FromSqlInterpolated(
            $"""SELECT * FROM owner_external_identities WHERE "Issuer" = {identity.Issuer} FOR UPDATE""").SingleOrDefaultAsync(ct);

        if (provider.HostManaged)
        {
            if (existingIdentity is not null
                && (existingIdentity.OriginKind != ExternalAuthConstants.OriginHostManaged
                    || !ExternalAuthIdentityMatcher.MatchesBoundIdentity(existingIdentity, identity)))
                return Denied();

            if (owner.OidcIssuer is not null || owner.OidcSubject is not null)
            {
                if (!string.Equals(owner.OidcIssuer, identity.Issuer, StringComparison.Ordinal)
                    || !string.Equals(owner.OidcSubject, identity.Subject, StringComparison.Ordinal))
                    return Denied();
            }
            else if (!ExternalAuthIdentityMatcher.MatchesPreauthorization(provider, identity))
            {
                return Denied();
            }
            // Always ensure legacy S7 dual-write on host-managed verification.
            owner.OidcIssuer ??= identity.Issuer;
            owner.OidcSubject ??= identity.Subject;
        }
        else if (existingIdentity is not null)
        {
            if (existingIdentity.OriginKind != ExternalAuthConstants.OriginDatabase
                || !ExternalAuthIdentityMatcher.MatchesBoundIdentity(existingIdentity, identity))
                return Denied();
        }
        else if (dbProvider is not null)
        {
            var freshProvider = provider with
            {
                AllowedOwnerSubject = dbProvider.AllowedOwnerSubject,
                AllowedOwnerEmail = dbProvider.AllowedOwnerEmail,
                AllowedGoogleHostedDomain = dbProvider.AllowedGoogleHostedDomain,
                Enabled = dbProvider.Enabled,
                Version = dbProvider.Version
            };
            if (!ExternalAuthIdentityMatcher.MatchesPreauthorization(freshProvider, identity))
                return Denied();
        }
        else if (!ExternalAuthIdentityMatcher.MatchesPreauthorization(provider, identity))
        {
            return Denied();
        }

        var deviceRow = await db.DeviceLoginRequests.FromSqlInterpolated(
            $"""SELECT * FROM device_login_requests WHERE "Id" = {deviceCookie.RequestId} FOR UPDATE""").SingleOrDefaultAsync(ct);
        if (deviceRow is null || deviceRow.Status != ExternalAuthConstants.DeviceStatusPending || deviceRow.ExpiresAt <= now)
            return Denied();

        OwnerExternalIdentity resolvedIdentity;
        if (existingIdentity is not null)
        {
            existingIdentity.LastLoginAt = now;
            resolvedIdentity = existingIdentity;
        }
        else if (provider.HostManaged)
        {
            owner.OidcIssuer ??= identity.Issuer;
            owner.OidcSubject ??= identity.Subject;
            var hostIdentity = new OwnerExternalIdentity
            {
                Id = ExternalAuthConstants.LegacyBackfillIdentityId,
                OwnerId = LocalOwner.OwnerId,
                ProviderId = null,
                OriginKind = ExternalAuthConstants.OriginHostManaged,
                ProviderKind = provider.Kind,
                Issuer = identity.Issuer,
                Subject = identity.Subject,
                ExternalEmail = identity.Email,
                ExternalLogin = identity.ExternalLogin,
                DisplayName = identity.DisplayName,
                BoundAt = now,
                LastLoginAt = now
            };
            if (await db.OwnerExternalIdentities.AnyAsync(r => r.Id == hostIdentity.Id, ct))
                hostIdentity.Id = Guid.NewGuid();
            db.OwnerExternalIdentities.Add(hostIdentity);
            resolvedIdentity = hostIdentity;
        }
        else
        {
            resolvedIdentity = new OwnerExternalIdentity
            {
                Id = Guid.NewGuid(),
                OwnerId = LocalOwner.OwnerId,
                ProviderId = dbProvider?.Id ?? provider.Id,
                OriginKind = ExternalAuthConstants.OriginDatabase,
                ProviderKind = dbProvider?.Kind ?? provider.Kind,
                Issuer = identity.Issuer,
                Subject = identity.Subject,
                ExternalEmail = identity.Email,
                ExternalLogin = identity.ExternalLogin,
                DisplayName = identity.DisplayName,
                BoundAt = now,
                LastLoginAt = now
            };
            db.OwnerExternalIdentities.Add(resolvedIdentity);
        }

        var rotatedBrowserToken = PairingCodes.NewSecret();
        deviceRow.Status = ExternalAuthConstants.DeviceStatusVerified;
        deviceRow.VerifiedProviderId = dbProvider?.Id ?? provider.Id;
        deviceRow.VerifiedProviderVersion = dbProvider?.Version ?? provider.Version;
        deviceRow.VerifiedExternalIdentityId = resolvedIdentity.Id;
        deviceRow.VerifiedIssuer = identity.Issuer;
        deviceRow.VerifiedProviderSlug = dbProvider?.Slug ?? provider.Slug;
        deviceRow.VerifiedProviderDisplayName = dbProvider?.DisplayName ?? provider.DisplayName;
        deviceRow.VerifiedIdentitySummary = ExternalAuthIdentityMatcher.BuildIdentitySummary(provider, identity);
        deviceRow.VerifiedBrowserTokenHash = PairingCodes.Hash(rotatedBrowserToken);
        deviceRow.Version += 1;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        TransactionCookie.WriteDeviceAuthCookie(HttpContext, deviceRow.Id, rotatedBrowserToken, deviceRow.ExpiresAt - now);
        return RedirectWithoutLogging("/v1/auth/oidc/device-authorize/confirm");
    }

    internal static void PrepareCallback(HttpContext context)
    {
        SetResponseHeaders(context.Response);
        var state = context.Features.Get<OidcRequest>()?.State;
        context.RequestServices.GetRequiredService<OidcTransactionCookie>().Delete(context, state);
    }

    private Task<LocalOwner> LockOwnerAsync(CancellationToken ct) =>
        db.Owners.FromSqlInterpolated(
            $"""SELECT * FROM local_owner WHERE "Id" = {LocalOwner.OwnerId} FOR UPDATE""").SingleAsync(ct);

    private string? RedirectUri(string callbackPath)
    {
        var origin = urls.Origin;
        return origin.Length != 0 && string.Equals(origins.ForRequest(Request), origin, StringComparison.Ordinal)
            ? origin + callbackPath
            : null;
    }

    private void SetResponseHeaders() => SetResponseHeaders(Response);

    private static void SetResponseHeaders(HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        response.Headers["Referrer-Policy"] = "no-referrer";
    }

    private IActionResult LoginError(string error) => RedirectWithoutLogging("/?oidc_error=" + error);
    private IActionResult BindError(string error) => RedirectWithoutLogging("/settings?tab=auth&bind_error=" + error);

    private IActionResult RedirectWithoutLogging(string location)
    {
        Response.Headers.Location = location;
        return StatusCode(StatusCodes.Status302Found);
    }

    private IActionResult Denied()
    {
        const string message = "OIDC 登录被拒绝。此身份无法登录 Cairn。";
        if (Request.GetTypedHeaders().Accept.Any(value => value.MediaType.Value == "text/html" && value.Quality != 0))
        {
            Response.Headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'; base-uri 'none'";
            return new ContentResult
            {
                StatusCode = StatusCodes.Status403Forbidden,
                ContentType = "text/html; charset=utf-8",
                Content = $"""
                    <!doctype html>
                    <html lang="zh-CN"><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
                    <title>OIDC 登录被拒绝 · Cairn</title>
                    <main><h1>{message}</h1><p><a href="/?oidc_error=access_denied">返回 Cairn</a></p></main>
                    </html>
                    """
            };
        }
        return StatusCode(StatusCodes.Status403Forbidden, new { error = "access_denied", message });
    }
}
