using System.Net;

namespace Cairn.Server.Hosting;

internal sealed record RequestTransport(IPAddress? Peer, IPAddress? LocalAddress, int LocalPort, bool Proxied)
{
    internal static void Capture(HttpContext context, IReadOnlyList<IPNetwork> proxies, int? proxyPort)
    {
        var connection = context.Connection;
        var peer = Normalize(connection.RemoteIpAddress);
        var local = Normalize(connection.LocalIpAddress);
        var proxied = proxyPort == connection.LocalPort || (peer is not null && proxies.Any(network => network.Contains(peer)))
            || context.Request.Headers.Keys.Any(key => key.Equals("Forwarded", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)
                || key.Equals("X-Real-IP", StringComparison.OrdinalIgnoreCase));
        context.Features.Set(new RequestTransport(peer, local, connection.LocalPort, proxied));
    }

    internal static IPAddress? Normalize(IPAddress? address) =>
        address is { IsIPv4MappedToIPv6: true } ? address.MapToIPv4() : address;

    internal static bool IsLoopback(IPAddress? address) =>
        IPAddress.Loopback.Equals(address) || IPAddress.IPv6Loopback.Equals(address);

    internal static bool IsPrivate(IPAddress? address)
    {
        if (IsLoopback(address)) return true;
        return address?.GetAddressBytes() is [var a, var b, _, _]
            && (a == 10 || a == 172 && b is >= 16 and <= 31 || a == 192 && b == 168
                || a == 100 && b is >= 64 and <= 127);
    }

    internal static bool IsLoopbackHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || IPAddress.TryParse(host.Trim('[', ']'), out var address) && IsLoopback(Normalize(address));

    internal bool IsDirectLoopback => !Proxied && IsLoopback(Peer) && IsLoopback(LocalAddress);

    internal bool PortMatches(HttpRequest request) =>
        (request.Host.Port ?? (request.IsHttps ? 443 : 80)) == LocalPort;
}
