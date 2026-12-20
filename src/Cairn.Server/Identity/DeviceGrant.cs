using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Cairn.Server.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Cairn.Server.Identity;

internal sealed class DeviceGrant(CairnDbContext db, PairingCodes codes, AuthSessionPolicyService policy,
    IOpenIddictApplicationManager applications, IOpenIddictAuthorizationManager authorizations,
    IHttpContextAccessor http, TimeProvider clock)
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
}
