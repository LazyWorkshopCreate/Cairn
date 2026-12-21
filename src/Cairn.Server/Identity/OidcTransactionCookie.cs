using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace Cairn.Server.Identity;

internal sealed class OidcTransaction
{
    public required string State { get; init; }
    public required string Nonce { get; init; }
    public required string CodeVerifier { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required string ReturnTo { get; init; }
    public required string RedirectUri { get; init; }
}

internal sealed class OidcTransactionCookie(IDataProtectionProvider keys, BrowserCookiePolicy cookies,
    TimeProvider clock, PersonalAuthOptions auth)
{
    internal const string Name = "cairn_oidc_tx";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private readonly IDataProtector protector = keys.CreateProtector("Cairn.Server.OidcTx",
        auth.Oidc?.Authority ?? nameof(PersonalAuthMode.PersonalLocal), auth.Oidc?.ClientId ?? "-");

    internal OidcTransaction Create(string redirectUri, string? returnTo) => new()
    {
        State = PairingCodes.NewSecret(), Nonce = PairingCodes.NewSecret(), CodeVerifier = PairingCodes.NewSecret(),
        CreatedAt = clock.GetUtcNow(), ReturnTo = LocalReturnPath(redirectUri, returnTo), RedirectUri = redirectUri
    };

    internal void Write(HttpContext context, OidcTransaction transaction)
    {
        var options = Options(context.Request);
        options.MaxAge = Lifetime;
        context.Response.Cookies.Append(Name, protector.Protect(JsonSerializer.Serialize(transaction)), options);
    }

    internal void Delete(HttpContext context) => context.Response.Cookies.Delete(Name, Options(context.Request));

    internal OidcTransaction? Read(HttpRequest request, string state, string redirectUri)
    {
        if (request.Cookies[Name] is not { Length: > 0 and <= 4096 } protectedValue) return null;
        try
        {
            var transaction = JsonSerializer.Deserialize<OidcTransaction>(protector.Unprotect(protectedValue));
            var now = clock.GetUtcNow();
            return transaction is not null && transaction.CreatedAt <= now && now - transaction.CreatedAt < Lifetime
                && string.Equals(transaction.RedirectUri, redirectUri, StringComparison.Ordinal)
                && MatchesSecret(transaction.State, state) ? transaction : null;
        }
        catch (Exception error) when (error is CryptographicException or FormatException or JsonException)
        {
            return null;
        }
    }

    internal static bool MatchesSecret(string expected, string actual) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(actual));

    private CookieOptions Options(HttpRequest request) => cookies.Options(request, SameSiteMode.Lax, OidcRequest.Path);

    internal static string LocalReturnPath(string redirectUri, string? value)
    {
        if (value is not { Length: <= 1024 } || !value.StartsWith('/') || value.StartsWith("//", StringComparison.Ordinal)
            || value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == '\\'))
            return "/";
        // Keep the post-login redirect on the workbench, away from auth and visitor surfaces.
        var path = value.Split('?', '#')[0];
        var decoded = Uri.UnescapeDataString(path);
        if (decoded.StartsWith("//", StringComparison.Ordinal) || decoded.Contains('\\')
            || decoded.Any(char.IsControl) || decoded.Split('/').Any(segment => segment is "." or ".."))
            return "/";
        string[] reserved = ["/v1", "/connect", "/mcp", "/pair-web", "/login", "/share", "/p", "/s", "/_site-host"];
        if (reserved.Any(prefix => new PathString(decoded).StartsWithSegments(prefix))) return "/";
        return Uri.TryCreate(new Uri(redirectUri), value, out var target) ? target.PathAndQuery + target.Fragment : "/";
    }
}
