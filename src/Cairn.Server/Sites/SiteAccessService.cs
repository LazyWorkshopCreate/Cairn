using Cairn.Server.Data;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Sites;

public sealed class SiteAccessService(CairnDbContext db, SiteWriteCheckpoint checkpoint)
{
    public static IQueryable<Site> ReadableBy(CairnDbContext db, Guid? actor, bool includePublic = false) =>
        db.Sites.AsNoTracking().Where(site => site.OwnerUserId == actor || includePublic && site.IsPublic && !site.PublicLinksOnly);

    internal static IQueryable<Site> OwnedBy(CairnDbContext db, Guid? actor) =>
        db.Sites.Where(site => site.OwnerUserId == actor);

    internal Task<bool> IsOwnerAsync(Guid siteId, Guid? actor, CancellationToken ct) =>
        OwnedBy(db, actor).AnyAsync(site => site.Id == siteId, ct);

    internal async Task<WorkspaceRole> RecheckWriteRoleAsync(Site site, Guid actor, CancellationToken ct)
    {
        if (site.OwnerUserId != actor) return WorkspaceRole.None;
        await checkpoint.AfterRoleRecheckAsync(site.Id, ct);
        return WorkspaceRole.Owner;
    }

    public async Task<(Site? Site, WorkspaceRole Role)> ResolveAsync(
        Guid siteId, Guid? userId, CancellationToken ct, bool includePublic = false)
    {
        var site = await ReadableBy(db, userId, includePublic).SingleOrDefaultAsync(item => item.Id == siteId, ct);
        return (site, site is null ? WorkspaceRole.None : site.OwnerUserId == userId ? WorkspaceRole.Owner : WorkspaceRole.ReadOnly);
    }
}
