namespace Cairn.Server.Identity;

// Keep callback credentials out of model binding, request logs and diagnostic queries.
internal sealed class OidcRequest
{
    internal const string Path = "/v1/auth/oidc";
    internal const string LoginPath = Path + "/login";
    internal const string CallbackPath = Path + "/callback";
    internal const string ProvidersPath = Path + "/providers";
    internal const string DeviceAuthorizePath = Path + "/device-authorize";

    internal string? ProviderSlug { get; private init; }
    internal string? ReturnTo { get; private init; }
    internal string? Code { get; private init; }
    internal string? State { get; private init; }
    internal string? Issuer { get; private init; }
    internal string? DeviceHandle { get; private init; }
    internal bool ProviderError { get; private init; }

    internal static string ProviderLoginPath(string slug) => $"{ProvidersPath}/{slug}/login";
    internal static string ProviderCallbackPath(string slug) => $"{ProvidersPath}/{slug}/callback";

    internal static bool IsCallbackPath(PathString pathString, out string? slug)
    {
        slug = null;
        var path = pathString.Value?.TrimEnd('/');
        if (string.Equals(path, CallbackPath, StringComparison.OrdinalIgnoreCase))
            return true;
        return TryMatchProviderAction(path, "callback", out slug);
    }

    internal static void Capture(HttpContext context)
    {
        var request = context.Request;
        var path = request.Path.Value?.TrimEnd('/');
        if (string.Equals(path, CallbackPath, StringComparison.OrdinalIgnoreCase))
        {
            context.Features.Set(new OidcRequest
            {
                ProviderSlug = ExternalAuthConstants.LegacyEnvSlug,
                Code = Read(request.Query, "code", 4096),
                State = Read(request.Query, "state", 160),
                Issuer = request.Query.ContainsKey("iss") ? Read(request.Query, "iss", 512) ?? "" : null,
                ProviderError = request.Query.ContainsKey("error")
            });
        }
        else if (string.Equals(path, LoginPath, StringComparison.OrdinalIgnoreCase))
        {
            context.Features.Set(new OidcRequest
            {
                ProviderSlug = ExternalAuthConstants.LegacyEnvSlug,
                ReturnTo = Read(request.Query, "returnTo", 1024)
            });
        }
        else if (TryMatchProviderAction(path, "callback", out var callbackSlug))
        {
            context.Features.Set(new OidcRequest
            {
                ProviderSlug = callbackSlug,
                Code = Read(request.Query, "code", 4096),
                State = Read(request.Query, "state", 160),
                Issuer = request.Query.ContainsKey("iss") ? Read(request.Query, "iss", 512) ?? "" : null,
                ProviderError = request.Query.ContainsKey("error")
            });
        }
        else if (TryMatchProviderAction(path, "login", out var loginSlug))
        {
            context.Features.Set(new OidcRequest
            {
                ProviderSlug = loginSlug,
                ReturnTo = Read(request.Query, "returnTo", 1024)
            });
        }
        else if (string.Equals(path, DeviceAuthorizePath, StringComparison.OrdinalIgnoreCase))
        {
            context.Features.Set(new OidcRequest
            {
                DeviceHandle = Read(request.Query, "h", 128)
            });
        }
    }

    private static bool TryMatchProviderAction(string? path, string action, out string? slug)
    {
        slug = null;
        if (string.IsNullOrEmpty(path)) return false;
        const string prefix = ProvidersPath + "/";
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var rest = path[prefix.Length..];
        var sep = rest.IndexOf('/');
        if (sep <= 0) return false;
        var candidateSlug = rest[..sep];
        var restAction = rest[(sep + 1)..];
        if (!string.Equals(restAction, action, StringComparison.OrdinalIgnoreCase)) return false;
        slug = candidateSlug;
        return true;
    }

    private static string? Read(IQueryCollection query, string key, int max) =>
        query.TryGetValue(key, out var values) && values.Count == 1 && values[0] is { Length: > 0 } value
        && value.Length <= max ? value : null;
}
