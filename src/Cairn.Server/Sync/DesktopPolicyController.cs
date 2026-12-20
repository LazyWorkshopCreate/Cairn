using System.Security.Claims;
using Cairn.Server.Data;
using Cairn.Server.Hosting;
using Cairn.Server.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;

namespace Cairn.Server.Sync;

[ApiController, Authorize, Route("v1/sync/desktop-policy")]
public sealed class DesktopPolicyController(CairnDbContext db, IConfiguration configuration, TimeProvider clock)
    : ControllerBase
{
    [HttpGet, ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var ownerId))
            return Forbid();
        var browser = User.HasClaim(claim => claim.Type == "cairn_session_id");
        var desktop = McpAuthConstants.HasDeviceAuthMethod(User)
            && User.FindFirstValue("client_id") == DeviceClientRegistration.DesktopClientId
            && User.HasScope(McpAuthConstants.ReadScope);
        if (!browser && !desktop) return Forbid();

        var owner = await db.Owners.AsNoTracking().SingleOrDefaultAsync(row => row.Id == ownerId, ct);
        if (owner is null) return Forbid();
        var now = clock.GetUtcNow();
        var offlineLeaseDays = Math.Clamp(configuration.GetValue("Desktop:OfflineLeaseDays", 7), 0, 30);
        return Ok(new
        {
            ownerId,
            owner.DefaultWorkspaceId,
            instanceId = HttpContext.RequestServices.GetRequiredService<ServerInstanceSettings>().InstanceId,
            serverUtc = now,
            serverUnix = now.ToUnixTimeSeconds(),
            offlineLeaseExpiresUnix = now.AddDays(offlineLeaseDays).ToUnixTimeSeconds(),
            offlineLeaseDays,
            cacheLimitBytes = configuration.GetValue("Desktop:CacheLimitBytes", 2L * 1024 * 1024 * 1024),
            allowSiteOffline = false,
            manifestMaxNodes = configuration.GetValue("Desktop:ManifestMaxNodes", 20_000),
            manifestMaxBytes = configuration.GetValue("Desktop:ManifestMaxBytes", 8 * 1024 * 1024),
            defaultOfflinePersonalWorkspace = true
        });
    }
}
