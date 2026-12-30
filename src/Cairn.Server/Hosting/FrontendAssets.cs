using Cairn.Server.Identity;
using Microsoft.Extensions.FileProviders;
using Microsoft.AspNetCore.StaticFiles;

namespace Cairn.Server.Hosting;

internal sealed record FrontendAssets(string? WebRoot, string? ViewerRoot)
{
    internal string? WorkbenchIndex => WebRoot is null ? null : Path.Combine(WebRoot, "index.html");

    internal static FrontendAssets Discover(string contentRoot, IConfiguration configuration)
    {
        string? Find(string setting, string folder, string published)
        {
            if (configuration[setting] is { Length: > 0 } configured)
            {
                var path = Path.GetFullPath(configured, contentRoot);
                return File.Exists(Path.Combine(path, "index.html")) ? path : null;
            }

            var candidates = new[]
            {
                Path.Combine(AppContext.BaseDirectory, "wwwroot", published),
                Path.Combine(contentRoot, "wwwroot", published),
                Path.Combine(contentRoot, folder, "dist"),
                Path.GetFullPath(Path.Combine(contentRoot, "..", "..", folder, "dist"))
            };
            return candidates.FirstOrDefault(path => File.Exists(Path.Combine(path, "index.html")));
        }

        return new(Find("WebDistPath", "web", ""), Find("ViewerDistPath", "viewer", "_viewer/pdf"));
    }

    internal void UseStaticFiles(WebApplication app)
    {
        app.Map("/_viewer/pdf", viewer =>
        {
            if (ViewerRoot is null) return;
            var files = new PhysicalFileProvider(ViewerRoot);
            var types = new FileExtensionContentTypeProvider();
            types.Mappings[".bcmap"] = "application/octet-stream";
            types.Mappings[".mjs"] = "text/javascript";
            viewer.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
            viewer.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = files,
                ContentTypeProvider = types,
                OnPrepareResponse = context =>
                {
                    var headers = context.Context.Response.Headers;
                    headers.XContentTypeOptions = "nosniff";
                    headers["Referrer-Policy"] = "no-referrer";
                    var origin = context.Context.RequestServices.GetRequiredService<CanonicalOriginResolver>()
                        .ForRequest(context.Context.Request);
                    var cmapSource = origin is null ? "'none'" : origin + "/_viewer/pdf/";
                    headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; "
                        + $"worker-src 'self'; connect-src {cmapSource}; img-src data: blob:; font-src data: blob:; "
                        + "frame-ancestors 'self'; base-uri 'none'; form-action 'none'";
                }
            });
        });
        if (WebRoot is null) return;
        var provider = new PhysicalFileProvider(WebRoot);
        app.UseWhen(context => IsWorkbenchAsset(context.Request.Path), assets => assets.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = provider,
            OnPrepareResponse = context => context.Context.Response.Headers.XContentTypeOptions = "nosniff"
        }));
    }

    internal void MapWorkbench(WebApplication app, bool demoStudioEnabled = false)
    {
        if (!demoStudioEnabled)
            app.MapGet("/demo/studio", () => Results.NotFound()).WithMetadata(new PublicSurfaceAttribute());
        if (WorkbenchIndex is not { } index) return;
        var routes = new List<string> { "/welcome", "/login", "/knowledge/{**path}", "/tasks/{**path}", "/sites/{**path}", "/settings/{**path}", "/viewer" };
        if (demoStudioEnabled) routes.Add("/demo/studio");
        foreach (var route in routes)
        {
            app.MapGet(route, (HttpContext context) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                context.Response.Headers["Referrer-Policy"] = "no-referrer";
                context.Response.Headers.XContentTypeOptions = "nosniff";
                return Results.File(index, "text/html; charset=utf-8");
            }).WithMetadata(new PublicSurfaceAttribute());
        }
    }

    private static bool IsWorkbenchAsset(PathString path) =>
        path.StartsWithSegments("/assets") || path.StartsWithSegments("/fonts")
        || path.Value is "/markdown-theme-light.css" or "/markdown-theme-dark.css" or "/markdown-theme-system.css"
            or "/katex.min.css" or "/layout-init.js" or "/desktop-preview.css" or "/favicon.svg";
}
