using System.Security.Claims;
using Cairn.Server.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Cairn.Server.Identity;

internal sealed class DeviceTokenClaims(CairnDbContext db, IHttpContextAccessor http) : IClaimsTransformation
{
    public async Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
    {
        if (principal.HasClaim("device_checked", "true") || principal.HasClaim(claim => claim.Type == "cairn_session_id"))
            return principal;
        if (!McpAuthConstants.HasDeviceAuthMethod(principal) && !McpAuthConstants.HasMcpAuthMethod(principal))
            return new ClaimsPrincipal(new ClaimsIdentity());
        if (!Guid.TryParse(principal.GetClaim(Claims.Subject), out var id)
            || !long.TryParse(principal.FindFirstValue("auth_version"), out var version)
            || !await db.Owners.AnyAsync(owner => owner.Id == id && owner.AuthVersion == version,
                http.HttpContext?.RequestAborted ?? default))
            return new ClaimsPrincipal(new ClaimsIdentity());
        if (McpAuthConstants.HasMcpAuthMethod(principal)
            && (!principal.HasScope(McpAuthConstants.ReadScope) || !principal.HasAudience(McpAuthConstants.Audience)))
            return new ClaimsPrincipal(new ClaimsIdentity());

        var identity = new ClaimsIdentity(principal.Identity);
        identity.AddClaim(new(ClaimTypes.NameIdentifier, id.ToString()));
        identity.AddClaim(new(ClaimTypes.Name, LocalOwner.Name));
        identity.AddClaim(new("device_checked", "true"));
        return new ClaimsPrincipal(identity);
    }
}
