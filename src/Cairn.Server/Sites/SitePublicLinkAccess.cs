using System.Security.Cryptography;
using System.Text;
using Cairn.Server.Audit;
using Cairn.Server.Data;
using Cairn.Server.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Sites;

public sealed class SitePublicLinkAccess(CairnDbContext db, TimeProvider clock)
{
    public static string CookieName(Guid siteId) => $"cairn_public_{siteId:N}";

    public static string NewSlug() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(12));

    public static string? HashCode(string? code)
    {
        if (string.IsNullOrEmpty(code)) return null;
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(code, salt, 120_000, HashAlgorithmName.SHA256, 32);
        return $"{Convert.ToBase64String(salt)}:{Convert.ToBase64String(hash)}";
    }

    public static bool VerifyCode(string? code, string? stored)
    {
        if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(stored)) return false;
        var parts = stored.Split(':');
        if (parts.Length != 2) return false;
        try
        {
            var salt = Convert.FromBase64String(parts[0]);
            var expected = Convert.FromBase64String(parts[1]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(code, salt, 120_000, HashAlgorithmName.SHA256, 32);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException) { return false; }
    }

    public async Task<Guid?> ResolveActiveLinkAsync(HttpRequest request, Guid siteId, CancellationToken cancellationToken)
    {
        if (!request.Cookies.TryGetValue(CookieName(siteId), out var token)) return null;
        var hash = SiteBrowserAccess.Hash(token);
        if (hash is null) return null;
        var now = clock.GetUtcNow();
        var linkId = await db.SitePublicSessions.AsNoTracking().Where(session => session.TokenHash == hash
                && session.ExpiresAt > now)
            .Join(ActiveLinks(db, now), session => session.LinkId, link => link.Id,
                (session, link) => link)
            .Join(db.Sites.AsNoTracking(), link => link.SiteId, site => site.Id,
                (link, site) => new { link, site })
            .Where(item => item.site.Id == siteId && item.site.IsPublic && item.site.PublicLinksOnly)
            .Select(item => (Guid?)item.link.Id)
            .FirstOrDefaultAsync(cancellationToken);
        return linkId;
    }

    internal static IQueryable<SitePublicLink> ActiveLinks(CairnDbContext db, DateTimeOffset now) =>
        db.SitePublicLinks.AsNoTracking().Where(link => link.PausedAt == null && link.RevokedAt == null
            && (link.ExpiresAt == null || link.ExpiresAt > now));

    public async Task<string> IssueTicketAsync(SitePublicLink link, CancellationToken cancellationToken)
    {
        var token = SiteBrowserAccess.NewToken();
        db.SitePublicTickets.Add(new SitePublicTicket
        {
            LinkId = link.Id,
            SiteId = link.SiteId,
            TokenHash = SiteBrowserAccess.Hash(token)!,
            ExpiresAt = clock.GetUtcNow().AddMinutes(2)
        });
        await db.SaveChangesAsync(cancellationToken);
        return token;
    }

    public async Task<(string Token, DateTimeOffset Expires)> CreateSessionAsync(SitePublicLink link,
        CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var expires = now.AddHours(8);
        if (link.ExpiresAt is { } linkExpiry && linkExpiry < expires) expires = linkExpiry;
        var token = SiteBrowserAccess.NewToken();
        db.SitePublicSessions.Add(new SitePublicSession
        {
            LinkId = link.Id, TokenHash = SiteBrowserAccess.Hash(token)!, ExpiresAt = expires
        });
        await db.SaveChangesAsync(cancellationToken);
        return (token, expires);
    }

    public async Task IssueSessionAsync(HttpResponse response, SitePublicLink link,
        CancellationToken cancellationToken)
    {
        var (token, expires) = await CreateSessionAsync(link, cancellationToken);
        var opaque = BrowserCookiePolicy.CanUseOpaqueSubresourceCookie(response.HttpContext.Request);
        response.Cookies.Append(CookieName(link.SiteId), token, new CookieOptions
        {
            HttpOnly = true, Secure = opaque,
            SameSite = opaque ? SameSiteMode.None : SameSiteMode.Lax,
            Path = $"/s/{link.SiteId:D}/", Expires = expires
        });
    }

    public void IssueSubdomainSessionCookie(HttpResponse response, Guid siteId, string token, DateTimeOffset expires)
    {
        response.Cookies.Append(CookieName(siteId), token, new CookieOptions
        {
            HttpOnly = true, Secure = BrowserCookiePolicy.Secure(response.HttpContext.Request),
            SameSite = SameSiteMode.Lax, Path = "/", Expires = expires
        });
    }

    internal enum SharingTransitionOutcome
    {
        Updated,
        NotFound,
        OwnerOnly,
    }

    /// <summary>
    /// Serializes every sharing, public-link and release decision on the site row. Callers must
    /// already be inside a transaction; the row lock is held until that transaction commits.
    /// </summary>
    internal static Task<Site?> LockSiteAsync(CairnDbContext db, Guid siteId, CancellationToken cancellationToken) =>
        db.Sites.FromSqlInterpolated($"SELECT * FROM sites WHERE \"Id\" = {siteId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);

    internal static async Task ApplyTransitionAsync(CairnDbContext db, TimeProvider clock, Site locked,
        bool enabled, SitePublicLink? newLink, CancellationToken ct)
    {
        await db.Sites.Where(item => item.Id == locked.Id)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.IsPublic, enabled)
                .SetProperty(item => item.PublicLinksOnly, enabled)
                .SetProperty(item => item.SharingGeneration, item => item.SharingGeneration + 1)
                .SetProperty(item => item.MetadataVersion, item => item.MetadataVersion + 1), ct);
        if (!enabled)
        {
            await db.SitePublicLinks.Where(link => link.SiteId == locked.Id && link.RevokedAt == null)
                .ExecuteUpdateAsync(setters => setters.SetProperty(link => link.RevokedAt, clock.GetUtcNow()), ct);
        }
        else if (newLink is not null)
        {
            db.SitePublicLinks.Add(newLink);
            await db.SaveChangesAsync(ct);
        }
    }

    internal static async Task<SharingTransitionOutcome> TransitionSharingAsync(
        CairnDbContext db,
        TimeProvider clock,
        Guid siteId,
        Guid actorUserId,
        bool allowDirectPublicOverride,
        bool enabled,
        SitePublicLink? newLink,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await LockSiteAsync(db, siteId, cancellationToken);
        var managed = SiteAccessService.OwnedBy(db, actorUserId);
        var owned = SiteAccessService.OwnedBy(db, actorUserId);
        var target = managed.Where(item => item.Id == siteId
            && (!item.IsPublic || item.PublicLinksOnly
                || allowDirectPublicOverride && owned.Any(o => o.Id == siteId)));

        var updated = await target.ExecuteUpdateAsync(setters => setters
            .SetProperty(item => item.IsPublic, enabled)
            .SetProperty(item => item.PublicLinksOnly, enabled)
            // Every enable/disable cycle starts a new sharing epoch so a link issuer that only
            // pre-checked the switch state can detect that it crossed a disable/re-enable cycle.
            .SetProperty(item => item.SharingGeneration, item => item.SharingGeneration + 1)
            .SetProperty(item => item.MetadataVersion, item => item.MetadataVersion + 1),
            cancellationToken);
        if (updated != 1)
        {
            var current = await managed.AsNoTracking()
                .Where(item => item.Id == siteId)
                .Select(item => new { item.IsPublic, item.PublicLinksOnly })
                .SingleOrDefaultAsync(cancellationToken);
            if (current is null) return SharingTransitionOutcome.NotFound;
            if (current.IsPublic && !current.PublicLinksOnly)
                return SharingTransitionOutcome.OwnerOnly;
            return SharingTransitionOutcome.NotFound;
        }

        if (!enabled)
        {
            await db.SitePublicLinks.Where(link => link.SiteId == siteId && link.RevokedAt == null)
                .ExecuteUpdateAsync(setters => setters.SetProperty(link => link.RevokedAt, clock.GetUtcNow()),
                    cancellationToken);
        }
        else if (newLink is not null)
        {
            db.SitePublicLinks.Add(newLink);
            await db.SaveChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return SharingTransitionOutcome.Updated;
    }
}
