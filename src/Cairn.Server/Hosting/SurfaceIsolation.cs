using Cairn.Server.Sites;
using Cairn.Server.Identity;

namespace Cairn.Server.Hosting;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
internal sealed class PublicSurfaceAttribute : Attribute;

internal sealed class SurfaceIsolation(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, SiteHostPolicy hosts)
    {
        var path = context.Request.Path;
        var siteHost = hosts.MatchesAnySiteHost(context.Request);
        if ((siteHost || path.StartsWithSegments("/share") || path.StartsWithSegments("/p")
            || path.StartsWithSegments("/s") || path.StartsWithSegments("/_site-host"))
            && context.RequestServices.GetService<Vault.VaultPolicy>()?.Current.RecoveryIsolated == true)
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        if (Cairn.Server.Files.ViewerHostPolicy.IsViewerHtmlPreviewPath(path) || path.StartsWithSegments("/_viewer/pdf"))
        {
            context.Request.Headers.Remove("Authorization");
            context.Request.Headers.Remove("Cookie");
        }
        var subdomain = hosts.TryMatchSubdomain(context.Request, out _);
        if (siteHost && !(path.StartsWithSegments("/s") || path.StartsWithSegments("/p")
            || path.StartsWithSegments("/_site-host") || path.Equals("/robots.txt")
            || subdomain && !IsReserved(path)))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        if (path.StartsWithSegments("/v1/site-previews", out var previewPath))
        {
            context.Request.Headers.Remove("Authorization");
            var siteSegment = previewPath.Value?.Split('/', 3).ElementAtOrDefault(1);
            var prefix = Guid.TryParseExact(siteSegment, "D", out var siteId)
                ? SitePreviewController.PreviewCookieName(siteId) + "=" : null;
            context.Request.Headers.Cookie = prefix is null ? string.Empty : string.Join("; ",
                SplitCookies(context.Request.Headers.Cookie)
                    .Where(cookie => cookie.StartsWith(prefix, StringComparison.Ordinal)));
        }
        if (siteHost || path.StartsWithSegments("/share") || path.StartsWithSegments("/s")
            || path.StartsWithSegments("/p") || path.StartsWithSegments("/_site-host"))
        {
            context.Request.Headers.Remove("Authorization");
            var cookies = SplitCookies(context.Request.Headers.Cookie);
            context.Request.Headers.Cookie = string.Join("; ", cookies.Where(cookie =>
                !BrowserCookieNames.IsOwnerCookie(cookie)
                && (cookie.StartsWith("cairn_share=", StringComparison.Ordinal)
                    || cookie.StartsWith("cairn_site_", StringComparison.Ordinal)
                        && !cookie.StartsWith("cairn_site_preview_", StringComparison.Ordinal)
                    || cookie.StartsWith("cairn_public_", StringComparison.Ordinal))));
        }
        if (siteHost && path.Equals("/robots.txt"))
        {
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync("User-agent: *\nDisallow: /\n");
            return;
        }
        if (subdomain && !path.StartsWithSegments("/_site-host"))
            context.Request.Path = "/_site-host" + path;
        await next(context);
    }

    private static IEnumerable<string> SplitCookies(Microsoft.Extensions.Primitives.StringValues headers) =>
        headers.SelectMany(header => (header ?? string.Empty).Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

    private static bool IsReserved(PathString path) => path.StartsWithSegments("/v1") || path.StartsWithSegments("/mcp")
        || path.StartsWithSegments("/share") || path.StartsWithSegments("/pair-web") || path.StartsWithSegments("/connect")
        || path.StartsWithSegments("/downloads") || path.StartsWithSegments("/_viewer") || path.StartsWithSegments("/health")
        || path.Equals("/agent-setup.md");
}
