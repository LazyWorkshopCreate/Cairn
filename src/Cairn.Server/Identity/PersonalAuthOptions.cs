using Cairn.Server.Hosting;

namespace Cairn.Server.Identity;

public enum PersonalAuthMode
{
    PersonalLocal,
    PersonalOidc
}

public sealed record PersonalAuthOptions(PersonalAuthMode Mode, bool LoopbackRequirePairing, PersonalOidcOptions? Oidc = null)
{
    internal static PersonalAuthOptions Read(IConfiguration config)
    {
        var mode = config["CAIRN_AUTH_MODE"] ?? config["Auth:Mode"] ?? nameof(PersonalAuthMode.PersonalLocal);
        var value = mode switch
        {
            nameof(PersonalAuthMode.PersonalLocal) => PersonalAuthMode.PersonalLocal,
            nameof(PersonalAuthMode.PersonalOidc) => PersonalAuthMode.PersonalOidc,
            _ => throw new InvalidOperationException("Auth:Mode must be PersonalLocal or PersonalOidc.")
        };
        return new(value, config.GetValue("CAIRN_LOOPBACK_REQUIRE_PAIRING", false),
            value == PersonalAuthMode.PersonalOidc ? PersonalOidcOptions.Read(config.GetSection("Auth:Oidc")) : null);
    }

    internal bool CanUseLoopback(HttpRequest request, CanonicalOriginResolver origins) =>
        !LoopbackRequirePairing && (Mode == PersonalAuthMode.PersonalLocal || Oidc?.AllowLocalLoopbackWithoutLogin == true)
        && request.HttpContext.Features.Get<RequestTransport>() is { IsDirectLoopback: true }
        && RequestTransport.IsLoopbackHost(request.Host.Host) && origins.ForRequest(request) is not null;
}

public sealed class PersonalOidcOptions
{
    private PersonalOidcOptions() { }

    public required string Authority { get; init; }
    public required string ClientId { get; init; }
    internal string? ClientSecret { get; init; }
    public required string Scopes { get; init; }
    internal string? OwnerSubject { get; init; }
    internal string? OwnerEmail { get; init; }
    public bool AllowLocalLoopbackWithoutLogin { get; init; }

    internal static PersonalOidcOptions Read(IConfigurationSection config)
    {
        var authority = config["Authority"];
        if (authority is not { Length: <= 512 } || !TryEndpoint(authority, allowQuery: false, out _))
            throw new InvalidOperationException("Auth:Oidc:Authority must be an HTTPS issuer URL or an HTTP loopback issuer URL.");
        var clientId = config["ClientId"]?.Trim();
        if (string.IsNullOrEmpty(clientId))
            throw new InvalidOperationException("Auth:Oidc:ClientId is required.");
        var subject = NonBlank(config["OwnerSubject"]);
        var email = NonBlank(config["OwnerEmail"])?.Trim();
        if (subject is null && email is null)
            throw new InvalidOperationException("Auth:Oidc requires OwnerSubject or OwnerEmail.");
        if (subject is { Length: > 255 })
            throw new InvalidOperationException("Auth:Oidc:OwnerSubject exceeds 255 characters.");
        var scopes = (config["Scopes"] ?? "openid profile email").Split(
            (char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (!scopes.Contains("openid", StringComparer.Ordinal)
            || email is not null && !scopes.Contains("email", StringComparer.Ordinal))
            throw new InvalidOperationException("Auth:Oidc:Scopes must include openid and must include email when OwnerEmail is set.");
        return new()
        {
            Authority = authority, ClientId = clientId, ClientSecret = NonBlank(config["ClientSecret"]),
            Scopes = string.Join(' ', scopes), OwnerSubject = subject, OwnerEmail = email,
            AllowLocalLoopbackWithoutLogin = config.GetValue("AllowLocalLoopbackWithoutLogin", false)
        };
    }

    internal static bool TryEndpoint(string value, bool allowQuery, out Uri endpoint)
    {
        endpoint = null!;
        if (value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == '\\' || c == '#')
            || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Host.Length == 0 || uri.Port <= 0
            || uri.Scheme is not ("https" or "http") || !allowQuery && value.Contains('?'))
            return false;
        var prefix = uri.Scheme + "://";
        if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var authority = value[prefix.Length..].Split('/', '?')[0];
        if (authority.Contains('@')) return false;
        if (uri.Scheme == "http")
        {
            var portSeparator = authority.LastIndexOf(':');
            var host = portSeparator > authority.LastIndexOf(']') ? authority[..portSeparator] : authority;
            if (!host.Equals("localhost", StringComparison.OrdinalIgnoreCase) && host is not ("127.0.0.1" or "[::1]"))
                return false;
        }
        endpoint = uri;
        return true;
    }

    private static string? NonBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
