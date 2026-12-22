using System.Net;
using System.Net.Sockets;
using Cairn.Server.Hosting;

namespace Cairn.Server.Identity;

public sealed record ExternalAuthOutboundOptions(
    Uri? OutboundProxy,
    bool ProxyAllowCustomOidc,
    bool AllowPrivateOidcHosts)
{
    internal static readonly IReadOnlySet<string> FixedProxyHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "accounts.google.com",
        "oauth2.googleapis.com",
        "www.googleapis.com",
        "github.com",
        "api.github.com"
    };

    internal static ExternalAuthOutboundOptions Read(IConfiguration config)
    {
        var rawProxy = config["CAIRN_AUTH_OUTBOUND_PROXY"];
        Uri? proxyUri = null;
        if (!string.IsNullOrWhiteSpace(rawProxy))
        {
            if (rawProxy.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))
                || !Uri.TryCreate(rawProxy, UriKind.Absolute, out var parsed)
                || parsed.Scheme is not ("http" or "https" or "socks5")
                || string.IsNullOrWhiteSpace(parsed.Host)
                || parsed.Port is < 1 or > 65535
                || parsed.Fragment.Length > 0)
            {
                throw new InvalidOperationException(
                    "CAIRN_AUTH_OUTBOUND_PROXY must be a valid http://, https://, or socks5:// URL without whitespace or control characters.");
            }
            proxyUri = parsed;
        }
        return new(
            proxyUri,
            config.GetValue("CAIRN_AUTH_PROXY_ALLOW_CUSTOM_OIDC", false),
            config.GetValue("CAIRN_ALLOW_PRIVATE_OIDC_HOSTS", false));
    }

    internal bool IsFixedProxyHost(Uri uri) =>
        string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
        && FixedProxyHosts.Contains(uri.IdnHost);

    internal bool CanUseProxyFor(Uri uri) =>
        OutboundProxy is not null
        && string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
        && (FixedProxyHosts.Contains(uri.IdnHost) || ProxyAllowCustomOidc);
}

internal static class ExternalAuthHttpClient
{
    internal const string PublicPool = "ExternalAuthPublic";
    internal const string LoopbackPool = "ExternalAuthLoopback";
    internal const string PrivatePool = "ExternalAuthPrivate";

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    private const long MaxResponseBytes = 1024 * 1024;

    internal static void Register(IServiceCollection services, ExternalAuthOutboundOptions options)
    {
        services.AddSingleton(options);

        services.AddHttpClient(PublicPool, ConfigureClient)
            .RemoveAllLoggers()
            .AddHttpMessageHandler(() => new PublicPoolPolicyHandler(options))
            .ConfigurePrimaryHttpMessageHandler(() => CreatePublicHandler(options));

        services.AddHttpClient(LoopbackPool, ConfigureClient)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false,
                ActivityHeadersPropagator = null,
                ConnectCallback = (context, ct) => ConnectValidatedAsync(context, PoolKind.Loopback, options, ct)
            });

        services.AddHttpClient(PrivatePool, ConfigureClient)
            .RemoveAllLoggers()
            .AddHttpMessageHandler(() => new PrivatePoolHttpsOnlyHandler())
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false,
                ActivityHeadersPropagator = null,
                ConnectCallback = (context, ct) => ConnectValidatedAsync(context, PoolKind.Private, options, ct)
            });
    }

    internal static string SelectPool(Uri uri, ExternalAuthOutboundOptions options, bool allowLoopback = false)
    {
        if (allowLoopback && RequestTransport.IsLoopbackHost(uri.IdnHost))
            return LoopbackPool;
        if (options.OutboundProxy is not null && options.CanUseProxyFor(uri))
            return PublicPool;
        if (options.IsFixedProxyHost(uri))
            return PublicPool;
        return PrivatePool;
    }

    internal static HttpClient CreateClient(
        IHttpClientFactory factory,
        Uri uri,
        ExternalAuthOutboundOptions options,
        bool allowLoopback = false) =>
        factory.CreateClient(SelectPool(uri, options, allowLoopback));

    private static void ConfigureClient(HttpClient client)
    {
        client.Timeout = RequestTimeout;
        client.MaxResponseContentBufferSize = MaxResponseBytes;
    }

    private static SocketsHttpHandler CreatePublicHandler(ExternalAuthOutboundOptions options)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ActivityHeadersPropagator = null
        };
        if (options.OutboundProxy is { } proxyUri)
        {
            handler.UseProxy = true;
            var webProxy = new WebProxy(proxyUri) { BypassProxyOnLocal = false };
            if (!string.IsNullOrEmpty(proxyUri.UserInfo))
            {
                var sep = proxyUri.UserInfo.IndexOf(':');
                var user = sep >= 0 ? Uri.UnescapeDataString(proxyUri.UserInfo[..sep]) : Uri.UnescapeDataString(proxyUri.UserInfo);
                var pass = sep >= 0 ? Uri.UnescapeDataString(proxyUri.UserInfo[(sep + 1)..]) : string.Empty;
                webProxy.Credentials = new NetworkCredential(user, pass);
            }
            handler.Proxy = webProxy;
        }
        else
        {
            handler.UseProxy = false;
            handler.ConnectCallback = (context, ct) => ConnectValidatedAsync(context, PoolKind.PublicDirect, options, ct);
        }
        return handler;
    }

    internal enum PoolKind { PublicDirect, Loopback, Private }

    internal sealed class PrivatePoolHttpsOnlyHandler : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri is not { } uri
                || !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
                throw new HttpRequestException("ExternalAuthPrivate only permits HTTPS requests.");
            return base.SendAsync(request, ct);
        }
    }

    internal sealed class PublicPoolPolicyHandler(ExternalAuthOutboundOptions options) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri is not { } uri
                || !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
                throw new HttpRequestException("ExternalAuthPublic only permits HTTPS requests.");

            if (ExternalAuthHttpClient.IsOutboundLoopbackHost(uri.IdnHost))
                throw new HttpRequestException("ExternalAuthPublic does not permit loopback hosts.");

            if (options.OutboundProxy is not null
                && !ExternalAuthOutboundOptions.FixedProxyHosts.Contains(uri.IdnHost)
                && !options.ProxyAllowCustomOidc)
            {
                throw new HttpRequestException(
                    "Custom OIDC hosts are not allowed through CAIRN_AUTH_OUTBOUND_PROXY unless CAIRN_AUTH_PROXY_ALLOW_CUSTOM_OIDC=true.");
            }
            return base.SendAsync(request, ct);
        }
    }

    internal static async ValueTask<Stream> ConnectValidatedAsync(
        SocketsHttpConnectionContext context,
        PoolKind pool,
        ExternalAuthOutboundOptions options,
        CancellationToken ct)
    {
        var endpoint = context.DnsEndPoint;
        var addresses = await ResolveAndValidateAsync(endpoint.Host, pool, options.AllowPrivateOidcHosts, ct);
        Exception? lastError = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, endpoint.Port), ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                socket.Dispose();
                lastError = ex;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        throw lastError ?? new HttpRequestException("Could not connect to any validated address.");
    }

    internal static async Task<IPAddress[]> ResolveAndValidateAsync(
        string host,
        PoolKind pool,
        bool allowPrivateHosts,
        CancellationToken ct)
    {
        var trimmed = host.Trim('[', ']');
        var rawAddresses = IPAddress.TryParse(trimmed, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(trimmed, ct);
        return ValidateAddresses(rawAddresses, pool, allowPrivateHosts);
    }

    internal static IPAddress[] ValidateAddresses(
        IPAddress[] rawAddresses,
        PoolKind pool,
        bool allowPrivateHosts)
    {
        if (rawAddresses.Length == 0)
            throw new HttpRequestException("DNS returned no addresses for external auth host.");

        var normalized = new IPAddress[rawAddresses.Length];
        for (var i = 0; i < rawAddresses.Length; i++)
        {
            var addr = RequestTransport.Normalize(rawAddresses[i])!;
            if (!IsAddressAllowed(addr, pool, allowPrivateHosts))
                throw new HttpRequestException($"External auth connection to disallowed IP address ({addr}) was blocked.");
            normalized[i] = addr;
        }
        return normalized;
    }

    internal static bool IsOutboundLoopbackHost(string host)
    {
        var trimmed = host.Trim('[', ']');
        if (string.Equals(trimmed, "localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        return IPAddress.TryParse(trimmed, out var address) && IsOutboundLoopback(address);
    }

    internal static bool IsOutboundLoopback(IPAddress rawAddress)
    {
        var address = RequestTransport.Normalize(rawAddress)!;
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return address.GetAddressBytes()[0] == 127;
        return address.AddressFamily == AddressFamily.InterNetworkV6 && IPAddress.IPv6Loopback.Equals(address);
    }

    internal static bool IsAddressAllowed(IPAddress rawAddress, PoolKind pool, bool allowPrivateHosts)
    {
        var address = RequestTransport.Normalize(rawAddress)!;
        if (IsAlwaysBlocked(address))
            return false;

        var isLoopback = IsOutboundLoopback(address);
        return pool switch
        {
            PoolKind.Loopback => isLoopback,
            PoolKind.PublicDirect => !isLoopback && !IsPrivateOrNonPublic(address),
            PoolKind.Private => !isLoopback && (allowPrivateHosts || !IsPrivateOrNonPublic(address)),
            _ => false
        };
    }

    private static bool IsAlwaysBlocked(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            if (b[0] == 0) return true;                          // 0.0.0.0/8 unspecified
            if (b[0] == 169 && b[1] == 254) return true;         // 169.254.0.0/16 link-local & cloud metadata
            if (b[0] >= 224) return true;                        // 224.0.0.0/4 multicast & 240.0.0.0/4 reserved/broadcast
            return false;
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6Any)) return true;  // ::
            if (address.IsIPv6LinkLocal) return true;            // fe80::/10
            if (address.IsIPv6Multicast) return true;            // ff00::/8
            if (address.IsIPv6SiteLocal) return true;            // fec0::/10 deprecated
            return false;
        }
        return true;
    }

    private static bool IsPrivateOrNonPublic(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            if (b[0] == 10) return true;                                  // 10.0.0.0/8
            if (b[0] == 172 && b[1] is >= 16 and <= 31) return true;      // 172.16.0.0/12
            if (b[0] == 192 && b[1] == 168) return true;                  // 192.168.0.0/16
            if (b[0] == 100 && b[1] is >= 64 and <= 127) return true;     // 100.64.0.0/10 CGNAT/Tailscale
            if (b[0] == 192 && b[1] == 0 && b[2] == 0) return true;       // 192.0.0.0/24 IETF protocol
            if (b[0] == 192 && b[1] == 0 && b[2] == 2) return true;       // 192.0.2.0/24 TEST-NET-1
            if (b[0] == 198 && b[1] is 18 or 19) return true;             // 198.18.0.0/15 benchmarking
            if (b[0] == 198 && b[1] == 51 && b[2] == 100) return true;    // 198.51.100.0/24 TEST-NET-2
            if (b[0] == 203 && b[1] == 0 && b[2] == 113) return true;     // 203.0.113.0/24 TEST-NET-3
            return false;
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = address.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) return true;                       // fc00::/7 ULA
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8) return true; // 2001:db8::/32 doc
            return false;
        }
        return true;
    }
}
