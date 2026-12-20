using Cairn.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Workspaces;

public sealed class WorkspaceAccessService(CairnDbContext db)
{
    internal static IQueryable<Workspace> OwnedBy(CairnDbContext db, Guid? actor) =>
        db.Workspaces.Where(workspace => workspace.OwnerUserId == actor);

    public static IQueryable<Workspace> ReadableBy(CairnDbContext db, Guid? actor) =>
        OwnedBy(db, actor).AsNoTracking().Where(workspace => workspace.ArchivedAt == null);

    public async Task<(Workspace? Workspace, WorkspaceRole Role)> ResolveAsync(
        Guid workspaceId, Guid? userId, CancellationToken cancellationToken)
    {
        var workspace = await ReadableBy(db, userId).SingleOrDefaultAsync(item => item.Id == workspaceId, cancellationToken);
        return (workspace, workspace is null ? WorkspaceRole.None : WorkspaceRole.Owner);
    }
}
