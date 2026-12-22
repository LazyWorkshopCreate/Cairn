using System.Security.Claims;
using Cairn.Server.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Identity;

public sealed class WebSessionIssuer(CairnDbContext db, AuthSessionPolicyService policy, BrowserCsrf csrf, TimeProvider clock)
{
    internal async Task<(WebSession Session, string? Secret)> CreateAsync(
        LocalOwner owner,
        string loginMethod,
        string? userAgent,
        CancellationToken ct,
        Guid? externalIdentityId = null,
        string? authIssuer = null,
        string? authProviderSlug = null,
        string? authProviderDisplayName = null)
    {
        var now = clock.GetUtcNow();
        var lifetimes = await policy.GetAsync(ct);
        var secret = loginMethod == "loopback" ? null : PairingCodes.NewSecret();
        var session = new WebSession
        {
            UserId = owner.Id, AuthVersion = owner.AuthVersion, CreatedAt = now,
            ExpiresAt = now + lifetimes.SessionLifetime,
            RefreshExpiresAt = now + (secret is null ? lifetimes.SessionLifetime : lifetimes.RefreshTokenLifetime),
            LoginMethod = loginMethod,
            UserAgent = userAgent?[..Math.Min(userAgent.Length, 256)],
            RefreshTokenHash = PairingCodes.Hash(secret ?? PairingCodes.NewSecret()),
            ExternalIdentityId = externalIdentityId,
            AuthIssuer = authIssuer,
            AuthProviderSlug = authProviderSlug,
            AuthProviderDisplayName = authProviderDisplayName
        };
        db.WebSessions.Add(session);
        await db.SaveChangesAsync(ct);
        return (session, secret);
    }

    internal async Task<(WebSession Session, string? Secret)?> RefreshAsync(string? credential, CancellationToken ct)
    {
        if (credential is not { Length: 76 } || credential[32] != '.'
            || !Guid.TryParseExact(credential[..32], "N", out var id) || !PairingCodes.IsSecret(credential[33..]))
            return null;
        var now = clock.GetUtcNow();
        var hash = PairingCodes.Hash(credential[33..]);
        var active = db.WebSessions.AsNoTracking().Where(row => row.Id == id && (row.LoginMethod == "pairing" || row.LoginMethod == "oidc" || row.LoginMethod == "oauth")
            && row.RevokedAt == null && row.RefreshExpiresAt > now
            && db.Owners.Any(owner => owner.Id == row.UserId && owner.AuthVersion == row.AuthVersion));
        var lifetimes = await policy.GetAsync(ct);
        var secret = PairingCodes.NewSecret();
        var nextHash = PairingCodes.Hash(secret);
        var changed = await active.Where(row => row.RefreshTokenHash == hash)
            .ExecuteUpdateAsync(set => set
                .SetProperty(row => row.RefreshTokenHash, nextHash)
                .SetProperty(row => row.PreviousRefreshTokenHash, hash)
                .SetProperty(row => row.PreviousRefreshGraceUntil, now.AddSeconds(10))
                .SetProperty(row => row.LastExtendedAt, now)
                .SetProperty(row => row.ExpiresAt, now + lifetimes.SessionLifetime)
                .SetProperty(row => row.RefreshExpiresAt, now + lifetimes.RefreshTokenLifetime), ct);
        var session = await active.SingleOrDefaultAsync(row => changed == 1 && row.RefreshTokenHash == nextHash
            || row.PreviousRefreshTokenHash == hash && row.PreviousRefreshGraceUntil > now, ct);
        return session is null ? null : (session, changed == 1 ? secret : null);
    }

    internal async Task<string> WriteCookiesAsync(HttpContext http, WebSession session, string? secret, bool issueCsrf = true)
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new(ClaimTypes.NameIdentifier, session.UserId.ToString()), new(ClaimTypes.Name, LocalOwner.Name),
                new("cairn_session_id", session.Id.ToString())], CookieAuthenticationDefaults.AuthenticationScheme));
        await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal,
            new AuthenticationProperties { ExpiresUtc = session.ExpiresAt, IsPersistent = true });
        if (secret is not null)
        {
            var options = http.RequestServices.GetRequiredService<BrowserCookiePolicy>()
                .Options(http.Request, SameSiteMode.Lax, "/v1/auth");
            options.Expires = session.RefreshExpiresAt;
            http.Response.Cookies.Append(BrowserCookieNames.Refresh, $"{session.Id:N}.{secret}", options);
        }
        http.Response.Headers.CacheControl = "no-store";
        return issueCsrf ? csrf.Issue(http) : http.Request.Cookies[BrowserCookieNames.Antiforgery]!;
    }

    internal static async Task ClearCookiesAsync(HttpContext http)
    {
        await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        var cookies = http.RequestServices.GetRequiredService<BrowserCookiePolicy>();
        http.Response.Cookies.Delete(BrowserCookieNames.Refresh, cookies.Options(http.Request, SameSiteMode.Lax, "/v1/auth"));
        http.Response.Cookies.Delete(BrowserCookieNames.Antiforgery, cookies.Options(http.Request, SameSiteMode.Strict));
    }
}
