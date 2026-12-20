using Cairn.Server.Identity;

namespace Cairn.Server.Files;

public sealed class ViewerHostPolicy(CanonicalOriginResolver origins)
{
    public string? Origin => origins.TrustedRequestOrigin;

    public static bool IsViewerHtmlPreviewPath(PathString path) =>
        path.StartsWithSegments("/v1/viewer/html-preview");

    internal static string InteractivePreviewCsp(string origin) =>
        "sandbox allow-scripts; default-src 'none'; img-src data: blob:; style-src 'unsafe-inline'; "
        + "script-src 'unsafe-inline'; connect-src 'none'; object-src 'none'; base-uri 'none'; "
        + $"form-action 'none'; frame-ancestors {origin}";
}
