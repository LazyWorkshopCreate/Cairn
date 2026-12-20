using System.Security.Cryptography;
using System.Text;
using Cairn.Server.Data;
using Cairn.Server.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Sites;

internal sealed record SiteSessionProvenance(bool WebSessionAuthorized);

public sealed class SiteBrowserAccess(CairnDbContext db, TimeProvider clock)
{
    public static string CookieName(Guid siteId) => $"cairn_site_{siteId:N}";

    public static string NewToken() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    public static string? Hash(string? token, Guid? previewReleaseId = null) => token is { Length: 43 }
        ? Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(
            previewReleaseId is { } release ? $"preview:{release:N}:{token}" : token))) : null;

    public async Task<Guid?> ResolveUserAsync(HttpRequest request, Guid siteId, CancellationToken cancellationToken)
    {
        if (!request.Cookies.TryGetValue(CookieName(siteId), out var token)) return null;
        return await ResolveTokenUserAsync(token, siteId, cancellationToken, request.HttpContext);
    }

    public async Task<Guid?> ResolveTokenUserAsync(string? token, Guid siteId, CancellationToken cancellationToken,
        HttpContext? request = null, Guid? previewReleaseId = null)
    {
        var hash = Hash(token, previewReleaseId);
        if (hash is null) return null;
        var session = await db.SiteBrowserSessions.AsNoTracking()
            .Where(item => item.SiteId == siteId && item.TokenHash == hash && item.ExpiresAt > clock.GetUtcNow())
            .Join(db.Owners.AsNoTracking(), item => item.UserId, user => user.Id,
                (item, user) => new { item.UserId, item.WebSessionAuthorized, SessionVersion = item.AuthVersion, user.AuthVersion })
            .SingleOrDefaultAsync(cancellationToken);
        if (session is null || session.SessionVersion != session.AuthVersion) return null;
        request?.Features.Set(new SiteSessionProvenance(session.WebSessionAuthorized));
        return session.UserId;
    }
}
