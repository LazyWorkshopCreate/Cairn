using System.Net;
using Cairn.Server.Hosting;

namespace Cairn.Server.Identity;

public sealed class CanonicalOriginResolver(IHttpContextAccessor accessor, IConfiguration configuration)
{
    internal string? Configured { get; } = ReadOrigin(configuration, "CAIRN_PUBLIC_BASE_URL");
    private readonly bool allowLanHttp = configuration.GetValue<bool>("CAIRN_ALLOW_LAN_HTTP");

    internal string? TrustedRequestOrigin => accessor.HttpContext is { } context ? ForRequest(context.Request) : null;

    internal string? ForRequest(HttpRequest request)
    {
        var transport = request.HttpContext.Features.Get<RequestTransport>();
        if (transport is { IsDirectLoopback: true } && RequestTransport.IsLoopbackHost(request.Host.Host))
            return transport.PortMatches(request) ? Format(request) : null;

        if (Configured is { } canonical && Matches(request, new Uri(canonical))) return canonical;
        if ((!request.IsHttps && !allowLanHttp) || transport is not { Proxied: false } || !transport.PortMatches(request)
            || !RequestTransport.IsPrivate(transport.Peer) || !RequestTransport.IsPrivate(transport.LocalAddress))
            return null;
        var hostname = request.Host.Host.Trim('[', ']');
        return IPAddress.TryParse(hostname, out var address) && RequestTransport.Normalize(address)?.Equals(transport.LocalAddress) == true
            ? Format(request) : null;
    }

    internal static bool Matches(HttpRequest request, Uri origin) =>
        request.Scheme.Equals(origin.Scheme, StringComparison.OrdinalIgnoreCase)
        && request.Host.Host.Trim('[', ']').Equals(origin.IdnHost.Trim('[', ']'), StringComparison.OrdinalIgnoreCase)
        && (request.Host.Port ?? (request.IsHttps ? 443 : 80)) == origin.Port;

    private static string Format(HttpRequest request) =>
        new Uri($"{request.Scheme}://{request.Host.ToUriComponent()}").GetLeftPart(UriPartial.Authority);

    internal static string? ReadOrigin(IConfiguration config, string key)
    {
        var value = config[key];
        return string.IsNullOrWhiteSpace(value) ? null :
            ParseOrigin(value, config.GetValue<bool>("CAIRN_ALLOW_LAN_HTTP"), key).GetLeftPart(UriPartial.Authority);
    }

    internal static Uri ParseOrigin(string value, bool allowLanHttp, string label)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
            || uri.Host.Length == 0 || uri.UserInfo.Length != 0 || uri.AbsolutePath != "/"
            || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException($"{label} must be an HTTP or HTTPS origin.");
        if (uri.Scheme == "http" && !RequestTransport.IsLoopbackHost(uri.Host)
            && !uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            && !(allowLanHttp && IsPrivateHost(uri.IdnHost)))
            throw new ArgumentException($"{label} requires HTTPS outside explicitly enabled private hosts.");
        return uri;
    }

    private static bool IsPrivateHost(string host)
    {
        if (IPAddress.TryParse(host, out var ip)) return RequestTransport.IsPrivate(RequestTransport.Normalize(ip));
        if (!host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            var addresses = Dns.GetHostAddresses(host);
            return addresses.Length > 0 && addresses.All(ip => RequestTransport.IsPrivate(RequestTransport.Normalize(ip)));
        }
        catch (System.Net.Sockets.SocketException) { return false; }
    }
}

public sealed class CanonicalUrlBuilder(CanonicalOriginResolver resolver)
{
    public string Origin => resolver.Configured ?? resolver.TrustedRequestOrigin ?? string.Empty;

    public string Build(string path) => Origin + path;
}
