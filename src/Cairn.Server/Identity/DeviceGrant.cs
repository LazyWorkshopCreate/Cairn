using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cairn.Server.Data;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Cairn.Server.Identity;

internal sealed class DeviceGrant(
    CairnDbContext db,
    PairingCodes codes,
    AuthSessionPolicyService policy,
    IOpenIddictApplicationManager applications,
    IOpenIddictAuthorizationManager authorizations,
    IHttpContextAccessor http,
    TimeProvider clock)
    : IOpenIddictServerHandler<HandleTokenRequestContext>, IOpenIddictServerHandler<ApplyTokenResponseContext>, IAsyncDisposable
{
    private IDbContextTransaction? pairingTransaction;

    public async ValueTask HandleAsync(HandleTokenRequestContext context)
    {
        var request = context.Request;
        var ct = http.HttpContext?.RequestAborted ?? default;
        ClaimsPrincipal principal;
        if (request.GrantType == PairingCodes.GrantType)
        {
            var kind = request.ClientId switch
            {
                DeviceClientRegistration.ClientId => "cli",
                DeviceClientRegistration.DesktopClientId => "desktop",
                _ => null
            };
            if (kind is null)
            {
                context.Reject(Errors.InvalidClient);
                return;
            }

            pairingTransaction = await db.Database.BeginTransactionAsync(ct);
            var claim = await codes.ClaimAsync((string?)request["pairing_code"], kind, request.ClientId, ct);
            if (claim is not { } paired)
            {
                context.Reject(Errors.InvalidGrant);
                return;
            }

            var name = ((string?)request["device_name"])?.Trim();
            if (name is { Length: > 80 } || name?.Any(char.IsControl) == true)
            {
                context.Reject(Errors.InvalidRequest);
                return;
            }

            var application = await applications.FindByClientIdAsync(request.ClientId!, ct)
                ?? throw new InvalidOperationException("Device client is missing.");
            var scopes = request.GetScopes().Where(scope => scope is McpAuthConstants.ReadScope
                or McpAuthConstants.WriteScope or Scopes.OfflineAccess).ToArray();
            var descriptor = new OpenIddictAuthorizationDescriptor
            {
                ApplicationId = await applications.GetIdAsync(application, ct),
                CreationDate = clock.GetUtcNow(),
                Subject = paired.Owner.Id.ToString(),
                Status = Statuses.Valid,
                Type = AuthorizationTypes.Permanent,
                Properties =
                {
                    ["auth_source"] = JsonSerializer.SerializeToElement("pairing_code"),
                    ["device_name"] = JsonSerializer.SerializeToElement(string.IsNullOrEmpty(name) ? paired.Name : name),
                    ["auth_version"] = JsonSerializer.SerializeToElement(paired.Owner.AuthVersion)
                }
            };
            descriptor.Scopes.UnionWith(scopes);
            var authorization = await authorizations.CreateAsync(descriptor, ct);
            var identity = new ClaimsIdentity(TokenValidationParameters.DefaultAuthenticationType);
            identity.SetClaim(Claims.Subject, paired.Owner.Id.ToString())
                .SetClaim("auth_method", McpAuthConstants.AuthMethodDevice)
                .SetClaim("auth_version", paired.Owner.AuthVersion.ToString(CultureInfo.InvariantCulture));
            identity.SetDestinations(_ => [Destinations.AccessToken]);
            principal = new ClaimsPrincipal(identity);
            principal.SetScopes(scopes).SetAuthorizationId(await authorizations.GetIdAsync(authorization, ct));
        }
        else if (request.GrantType == ExternalAuthConstants.DeviceBrowserLoginGrantType)
        {
            if (request.ClientId is not (DeviceClientRegistration.ClientId or DeviceClientRegistration.DesktopClientId))
            {
                context.Reject(Errors.InvalidClient);
                return;
            }

            var requestedScopes = request.GetScopes();
            if (requestedScopes.IsEmpty || requestedScopes.Any(scope => scope is not (McpAuthConstants.ReadScope
                or McpAuthConstants.WriteScope or Scopes.OfflineAccess)))
            {
                context.Reject(Errors.InvalidScope);
                return;
            }

            var code = (string?)request["code"];
            var codeVerifier = (string?)request["code_verifier"];
            if (!PairingCodes.IsSecret(code) || !IsValidCodeVerifier(codeVerifier))
            {
                context.Reject(Errors.InvalidGrant);
                return;
            }

            var now = clock.GetUtcNow();
            var codeHash = PairingCodes.Hash(code!);
            pairingTransaction = await db.Database.BeginTransactionAsync(ct);

            var owner = await db.Owners.AsNoTracking().SingleAsync(ct);
            var row = await db.DeviceLoginRequests.FromSqlInterpolated(
                $"""SELECT * FROM device_login_requests WHERE "ExchangeCodeHash" = {codeHash} FOR UPDATE""")
                .SingleOrDefaultAsync(ct);

            if (row is null
                || !string.Equals(row.ClientId, request.ClientId, StringComparison.Ordinal)
                || row.Status != ExternalAuthConstants.DeviceStatusApproved
                || row.ConsumedAt is not null
                || row.CodeExpiresAt is not { } codeExpires || codeExpires <= now
                || row.ExpiresAt <= now
                || row.ApprovedAuthVersion != owner.AuthVersion
                || !MatchesCodeChallenge(codeVerifier!, row.CodeChallenge))
            {
                context.Reject(Errors.InvalidGrant);
                return;
            }

            // Re-verify binding and provider state at token exchange time inside the same transaction.
            var resolver = http.HttpContext?.RequestServices.GetRequiredService<ExternalAuthConfigurationResolver>();
            if (resolver is null || !await resolver.IsDeviceLoginEligibleAsync(owner, row, ct))
            {
                context.Reject(Errors.InvalidGrant);
                return;
            }

            var updated = await db.DeviceLoginRequests
                .Where(item => item.Id == row.Id
                    && item.Status == ExternalAuthConstants.DeviceStatusApproved
                    && item.ConsumedAt == null
                    && item.ExchangeCodeHash == codeHash)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(item => item.Status, ExternalAuthConstants.DeviceStatusConsumed)
                    .SetProperty(item => item.ConsumedAt, now)
                    .SetProperty(item => item.ExchangeCodeHash, (string?)null)
                    .SetProperty(item => item.CodeExpiresAt, (DateTimeOffset?)null)
                    .SetProperty(item => item.Version, item => item.Version + 1), ct);
            if (updated != 1)
            {
                context.Reject(Errors.InvalidGrant);
                return;
            }

            var application = await applications.FindByClientIdAsync(request.ClientId!, ct)
                ?? throw new InvalidOperationException("Device client is missing.");
            var scopes = requestedScopes.ToArray();
            var descriptor = new OpenIddictAuthorizationDescriptor
            {
                ApplicationId = await applications.GetIdAsync(application, ct),
                CreationDate = now,
                Subject = owner.Id.ToString(),
                Status = Statuses.Valid,
                Type = AuthorizationTypes.Permanent,
                Properties =
                {
                    ["auth_source"] = JsonSerializer.SerializeToElement("external_browser"),
                    ["provider_slug"] = JsonSerializer.SerializeToElement(row.VerifiedProviderSlug ?? ""),
                    ["provider_display_name"] = JsonSerializer.SerializeToElement(row.VerifiedProviderDisplayName ?? row.VerifiedProviderSlug ?? ""),
                    ["device_name"] = JsonSerializer.SerializeToElement(row.DeviceName),
                    ["auth_version"] = JsonSerializer.SerializeToElement(owner.AuthVersion)
                }
            };
            if (row.VerifiedExternalIdentityId is { } verifiedIdentityId)
                descriptor.Properties["external_identity_id"] = JsonSerializer.SerializeToElement(verifiedIdentityId.ToString());
            if (!string.IsNullOrEmpty(row.VerifiedIssuer))
                descriptor.Properties["auth_issuer"] = JsonSerializer.SerializeToElement(row.VerifiedIssuer);
            descriptor.Scopes.UnionWith(scopes);
            var authorization = await authorizations.CreateAsync(descriptor, ct);
            var identity = new ClaimsIdentity(TokenValidationParameters.DefaultAuthenticationType);
            identity.SetClaim(Claims.Subject, owner.Id.ToString())
                .SetClaim("auth_method", McpAuthConstants.AuthMethodDevice)
                .SetClaim("auth_version", owner.AuthVersion.ToString(CultureInfo.InvariantCulture));
            identity.SetDestinations(_ => [Destinations.AccessToken]);
            principal = new ClaimsPrincipal(identity);
            principal.SetScopes(scopes).SetAuthorizationId(await authorizations.GetIdAsync(authorization, ct));
        }
        else if (request.IsRefreshTokenGrantType())
        {
            var refresh = context.RefreshTokenPrincipal;
            if (refresh is null || !McpAuthConstants.HasDeviceAuthMethod(refresh)
                || !Guid.TryParse(refresh.GetClaim(Claims.Subject), out var ownerId)
                || !long.TryParse(refresh.FindFirstValue("auth_version"), out var version)
                || !await db.Owners.AnyAsync(owner => owner.Id == ownerId && owner.AuthVersion == version, ct))
            {
                context.Reject(Errors.InvalidGrant);
                return;
            }
            principal = refresh;
            if (!request.GetScopes().IsEmpty) principal.SetScopes(request.GetScopes());
        }
        else return;

        var lifetimes = await policy.GetAsync(ct);
        principal.SetAccessTokenLifetime(lifetimes.SessionLifetime).SetRefreshTokenLifetime(lifetimes.RefreshTokenLifetime);
        context.SignIn(principal);
    }

    public async ValueTask HandleAsync(ApplyTokenResponseContext context)
    {
        if (pairingTransaction is null) return;
        if (string.IsNullOrEmpty(context.Error) && !string.IsNullOrEmpty(context.Response.AccessToken))
            await pairingTransaction.CommitAsync();
        await DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (pairingTransaction is not { } transaction) return;
        pairingTransaction = null;
        await transaction.DisposeAsync();
    }

    private static bool IsValidCodeVerifier(string? verifier)
    {
        if (verifier is not { Length: >= 43 and <= 128 }) return false;
        foreach (var ch in verifier)
        {
            var ok = (ch >= 'A' && ch <= 'Z')
                || (ch >= 'a' && ch <= 'z')
                || (ch >= '0' && ch <= '9')
                || ch is '-' or '.' or '_' or '~';
            if (!ok) return false;
        }
        return true;
    }

    private static bool MatchesCodeChallenge(string verifier, string expectedChallenge)
    {
        var computed = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(computed),
            Encoding.ASCII.GetBytes(expectedChallenge));
    }
}
