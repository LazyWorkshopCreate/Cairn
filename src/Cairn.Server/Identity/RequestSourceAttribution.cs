using System.Security.Claims;

namespace Cairn.Server.Identity;

public sealed record RequestSourceAttribution(Guid ActorId, string Channel, string? ClientId)
{
    public static RequestSourceAttribution FromPrincipal(ClaimsPrincipal principal)
    {
        if (principal.Identity?.IsAuthenticated != true ||
            !Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var actorId))
        {
            throw new InvalidOperationException("An authenticated workspace user is required.");
        }

        var clientId = principal.FindFirstValue("client_id");
        if (McpAuthConstants.HasMcpAuthMethod(principal))
            return new(actorId, "mcp", clientId);
        if (!McpAuthConstants.HasDeviceAuthMethod(principal))
            return new(actorId, "web", null);

        var channel = clientId switch
        {
            DeviceClientRegistration.ClientId => "cli",
            DeviceClientRegistration.DesktopClientId => "desktop",
            _ => throw new InvalidOperationException("The authenticated device client is not registered.")
        };
        return new(actorId, channel, clientId);
    }
}
