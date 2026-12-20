namespace Cairn.Server.Identity;

// Keep callback credentials out of model binding, request logs and diagnostic queries.
internal sealed class OidcRequest
{
    internal const string Path = "/v1/auth/oidc";
    internal const string LoginPath = Path + "/login";
    internal const string CallbackPath = Path + "/callback";

    internal string? ReturnTo { get; private init; }
    internal string? Code { get; private init; }
    internal string? State { get; private init; }
    internal string? Issuer { get; private init; }
    internal bool ProviderError { get; private init; }

    internal static void Capture(HttpContext context)
    {
        var request = context.Request;
        var path = request.Path.Value?.TrimEnd('/');
        if (string.Equals(path, CallbackPath, StringComparison.OrdinalIgnoreCase))
            context.Features.Set(new OidcRequest
            {
                Code = Read(request.Query, "code", 4096), State = Read(request.Query, "state", 128),
                Issuer = request.Query.ContainsKey("iss") ? Read(request.Query, "iss", 512) ?? "" : null,
                ProviderError = request.Query.ContainsKey("error")
            });
        else if (string.Equals(path, LoginPath, StringComparison.OrdinalIgnoreCase))
            context.Features.Set(new OidcRequest { ReturnTo = Read(request.Query, "returnTo", 1024) });
    }

    private static string? Read(IQueryCollection query, string key, int max) =>
        query.TryGetValue(key, out var values) && values.Count == 1 && values[0] is { Length: > 0 } value
        && value.Length <= max ? value : null;
}
