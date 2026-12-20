using Cairn.Server.Data;
using Cairn.Server.Projects;
using Cairn.Server.Tasks;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Analytics;

public sealed record AnalyticsScope(string Key, Guid? ProjectId, Guid UserId);

public sealed class AnalyticsScopeService(CairnDbContext db, ProjectAccessService access)
{
    public async Task<AnalyticsScope> ResolveAsync(string scope, Guid actor, bool write, CancellationToken ct)
    {
        var projectId = TaskQueryService.ParseScope(scope);
        if (projectId is not Guid id)
        {
            if (!await db.Owners.AnyAsync(u => u.Id == actor, ct))
                throw new TrackingException(403, "forbidden");
            return new($"u:{actor:D}", null, actor);
        }
        var role = await access.RoleAsync(id, actor, ct);
        if (role == WorkspaceRole.None) throw new TrackingException(404, "not_found");
        if (write && role < WorkspaceRole.ReadWrite) throw new TrackingException(403, "forbidden");
        return new($"p:{id:D}", id, actor);
    }

    public IQueryable<Guid> VisibleProjects(AnalyticsScope scope)
    {
        var projects = access.ProjectsFor(scope.UserId);
        if (scope.ProjectId is Guid projectId)
            projects = projects.Where(p => db.ProjectClosures.Any(c => c.AncestorId == projectId && c.DescendantId == p.Id));
        return projects.Select(p => p.Id);
    }
}
