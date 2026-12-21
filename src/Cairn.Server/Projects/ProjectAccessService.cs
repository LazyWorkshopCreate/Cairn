using Cairn.Server.Data;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Projects;

public sealed class ProjectAccessService(CairnDbContext db)
{
    public IQueryable<Project> ProjectsFor(Guid actor, WorkspaceRole minimumRole = WorkspaceRole.ReadOnly) =>
        ProjectsOwnedBy(actor).Where(project => project.ArchivedAt == null && !db.ProjectClosures.Any(path =>
            path.DescendantId == project.Id && db.Projects.Any(ancestor =>
                ancestor.Id == path.AncestorId && ancestor.ArchivedAt != null)));

    internal async Task<Dictionary<Guid, WorkspaceRole>> ProjectRolesAsync(Guid actor, CancellationToken ct)
    {
        var ids = await ProjectsFor(actor).Select(project => project.Id).ToListAsync(ct);
        var roles = new Dictionary<Guid, WorkspaceRole>(ids.Count);
        foreach (var id in ids)
            roles[id] = WorkspaceRole.Owner;
        return roles;
    }

    internal IQueryable<Project> ProjectsOwnedBy(Guid actor) =>
        db.Projects.AsNoTracking().Where(project => project.OwnerUserId == actor);

    public async Task<WorkspaceRole> RoleAsync(Guid projectId, Guid actor, CancellationToken ct) =>
        await ProjectsFor(actor).AnyAsync(project => project.Id == projectId, ct) ? WorkspaceRole.Owner : WorkspaceRole.None;

    public IQueryable<Guid> HumanWritersIn(Guid projectId) => HumanWriterGrants()
        .Where(project => project.ProjectId == projectId).Select(project => project.UserId);

    public IQueryable<ProjectWriter> HumanWriterGrants() => ProjectsFor(Identity.LocalOwner.OwnerId)
        .Select(project => new ProjectWriter { ProjectId = project.Id, UserId = project.OwnerUserId });

    public sealed class ProjectWriter
    {
        public Guid ProjectId { get; init; }
        public Guid UserId { get; init; }
    }
}
