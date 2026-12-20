using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;

namespace Cairn.Server.Identity;

public sealed class BrowserCsrf(IDataProtectionProvider protection, CanonicalOriginResolver origins)
{
    private readonly ITimeLimitedDataProtector protector = protection.CreateProtector("Cairn.BrowserCsrf.v1")
        .ToTimeLimitedDataProtector();

    internal string Issue(HttpContext context)
    {
        var origin = origins.ForRequest(context.Request) ?? throw new InvalidOperationException("Unknown browser origin.");
        if (context.Request.Cookies.TryGetValue(BrowserCookieNames.Antiforgery, out var existing)
            && existing.Length <= 1024 && IsProtectedForOrigin(existing, origin))
            return existing;
        var payload = origin + "\n" + WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var token = protector.Protect(payload, TimeSpan.FromDays(90));
        var options = context.RequestServices.GetRequiredService<BrowserCookiePolicy>()
            .Options(context.Request, SameSiteMode.Strict);
        context.Response.Cookies.Append(BrowserCookieNames.Antiforgery, token, options);
        return token;
    }

    internal bool IsValid(HttpRequest request)
    {
        if (origins.ForRequest(request) is not { } origin || request.Headers.Origin != origin
            || request.Headers["Sec-Fetch-Site"] != "same-origin"
            || !request.Cookies.TryGetValue(BrowserCookieNames.Antiforgery, out var cookie)
            || cookie.Length > 1024
            || request.Headers["X-CSRF-TOKEN"] is not { Count: 1 } header
            || header[0] is not { } value || value.Length != cookie.Length
            || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(cookie), Encoding.UTF8.GetBytes(value)))
            return false;
        return IsProtectedForOrigin(cookie, origin);
    }

    private bool IsProtectedForOrigin(string token, string origin)
    {
        try { return protector.Unprotect(token).StartsWith(origin + "\n", StringComparison.Ordinal); }
        catch (Exception error) when (error is CryptographicException or FormatException) { return false; }
    }
}
