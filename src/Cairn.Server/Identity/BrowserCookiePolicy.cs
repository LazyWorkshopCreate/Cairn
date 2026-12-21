using Cairn.Server.Hosting;
using Cairn.Server.Sites;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace Cairn.Server.Identity;

internal sealed class BrowserCookiePolicy(IConfiguration configuration, CanonicalOriginResolver origins, SiteHostPolicy sites)
{
    private readonly bool allowLan = configuration.GetValue<bool>("CAIRN_ALLOW_LAN_HTTP");
    private readonly bool publicManagement = CanonicalOriginResolver.ReadOrigin(configuration, "CAIRN_PUBLIC_BASE_URL")
        ?.StartsWith("https://", StringComparison.Ordinal) == true;

    internal static bool Secure(HttpRequest request) =>
        request.HttpContext.RequestServices.GetRequiredService<BrowserCookiePolicy>().IsSecure(request);

    internal static bool CanUseOpaqueSubresourceCookie(HttpRequest request)
    {
        var transport = request.HttpContext.Features.Get<RequestTransport>();
        return request.IsHttps || transport is { IsDirectLoopback: true } || Secure(request);
    }

    internal bool IsSecure(HttpRequest request)
    {
        var transport = request.HttpContext.Features.Get<RequestTransport>();
        if (request.IsHttps || publicManagement || transport is not { Proxied: false }
            || !transport.PortMatches(request) || !RequestTransport.IsPrivate(transport.Peer)
            || !RequestTransport.IsPrivate(transport.LocalAddress))
            return true;

        if (sites.BaseUrl is { } siteOrigin && sites.MatchesAnySiteHost(request))
        {
            var loopbackSite = RequestTransport.IsLoopbackHost(siteOrigin.Host)
                || siteOrigin.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
            return siteOrigin.Scheme != "http" || !(allowLan || (transport.IsDirectLoopback && loopbackSite));
        }

        return !(allowLan || transport.IsDirectLoopback) || origins.ForRequest(request) is null;
    }

    internal CookieOptions Options(HttpRequest request, SameSiteMode sameSite, string path = "/") =>
        new() { HttpOnly = true, Secure = IsSecure(request), SameSite = sameSite, Path = path, IsEssential = true };

    internal sealed class SessionCookieManager : ICookieManager
    {
        private readonly ChunkingCookieManager inner = new();
        public string? GetRequestCookie(HttpContext context, string key) => inner.GetRequestCookie(context, key);

        public void AppendResponseCookie(HttpContext context, string key, string? value, CookieOptions options)
        {
            options.Secure = Secure(context.Request);
            inner.AppendResponseCookie(context, key, value, options);
        }

        public void DeleteCookie(HttpContext context, string key, CookieOptions options)
        {
            options.Secure = Secure(context.Request);
            inner.DeleteCookie(context, key, options);
        }
    }
}
