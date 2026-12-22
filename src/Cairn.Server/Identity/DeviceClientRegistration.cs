using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Cairn.Server.Identity;

internal static class DeviceClientRegistration
{
    public const string ClientId = "cairn-cli";
    public const string DesktopClientId = "cairn-desktop";

    internal static async Task EnsureAsync(IServiceProvider provider, CancellationToken ct)
    {
        var manager = provider.GetRequiredService<IOpenIddictApplicationManager>();
        foreach (var (clientId, name, device) in new[]
        {
            (DesktopClientId, "Cairn Desktop", true),
            (ClientId, "Cairn CLI", true),
            (McpAuthConstants.StaticMcpClientId, "Cairn MCP", false),
            (McpAuthConstants.PersonalMcpTokenClientId, "Cairn MCP Token", false)
        })
        {
            var descriptor = new OpenIddictApplicationDescriptor
            {
                ClientId = clientId, ClientType = ClientTypes.Public, DisplayName = name
            };
            if (device)
            {
                descriptor.Permissions.Add(Permissions.Endpoints.Token);
                descriptor.Permissions.Add(Permissions.GrantTypes.RefreshToken);
                descriptor.Permissions.Add(Permissions.Prefixes.GrantType + PairingCodes.GrantType);
                descriptor.Permissions.Add(Permissions.Prefixes.GrantType + ExternalAuthConstants.DeviceBrowserLoginGrantType);
                descriptor.Permissions.Add(Permissions.Prefixes.Scope + Scopes.OfflineAccess);
            }
            descriptor.Permissions.Add(Permissions.Prefixes.Scope + McpAuthConstants.ReadScope);
            descriptor.Permissions.Add(Permissions.Prefixes.Scope + McpAuthConstants.WriteScope);
            var existing = await manager.FindByClientIdAsync(clientId, ct);
            if (existing is null) await manager.CreateAsync(descriptor, ct);
            else if (!descriptor.Permissions.SetEquals(await manager.GetPermissionsAsync(existing, ct)))
                await manager.UpdateAsync(existing, descriptor, ct);
        }
    }
}
