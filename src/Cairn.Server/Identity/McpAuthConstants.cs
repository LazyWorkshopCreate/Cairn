using System.Security.Claims;
using OpenIddict.Abstractions;

namespace Cairn.Server.Identity;

internal static class McpAuthConstants
{
    public const string StaticMcpClientId = "cairn-mcp";
    public const string PersonalMcpTokenClientId = "cairn-mcp-token";
    public const string PolicyName = "CairnMcp";
    public const string Audience = "/mcp";
    public const string ReadScope = "cairn.read";
    public const string WriteScope = "cairn.write";
    public const string AuthMethodDevice = "device";
    public const string AuthMethodMcp = "mcp";

    public static bool HasMcpAuthMethod(ClaimsPrincipal principal) => principal.HasClaim("auth_method", AuthMethodMcp);
    public static bool HasDeviceAuthMethod(ClaimsPrincipal principal) => principal.HasClaim("auth_method", AuthMethodDevice);

    internal static bool IsAuthorizedMcpPrincipal(ClaimsPrincipal principal) =>
        principal.HasClaim("device_checked", "true") && HasMcpAuthMethod(principal)
        && principal.GetClaim(OpenIddictConstants.Claims.ClientId) is StaticMcpClientId or PersonalMcpTokenClientId
        && principal.HasAudience(Audience) && principal.HasScope(ReadScope);

    internal static string? ConfiguredOrigin(IConfiguration config) =>
        CanonicalOriginResolver.ReadOrigin(config, "CAIRN_PUBLIC_BASE_URL");
}
