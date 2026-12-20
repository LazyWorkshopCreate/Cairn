using System.Text.Json;
using Cairn.Server.Data;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Tasks;

public sealed class ProjectWorkflowResolver(CairnDbContext db)
{
    public static string Etag(Guid projectId, long version) => $"\"wf-{projectId:D}-{version}\"";

    public async Task<EffectiveProjectWorkflow> ResolveAsync(Guid projectId, CancellationToken ct)
    {
        var map = await ResolveBatchAsync([projectId], ct);
        return map[projectId];
    }

    public async Task<Dictionary<Guid, EffectiveProjectWorkflow>> ResolveBatchAsync(
        IEnumerable<Guid> projectIds, CancellationToken ct)
    {
        var ids = projectIds.Distinct().ToArray();
        var result = new Dictionary<Guid, EffectiveProjectWorkflow>(ids.Length);
        if (ids.Length == 0)
            return result;

        var ownRows = await db.ProjectWorkflows.AsNoTracking()
            .Where(w => ids.Contains(w.ProjectId))
            .ToDictionaryAsync(w => w.ProjectId, ct);

        var customAncestors = await (
            from closure in db.ProjectClosures.AsNoTracking()
            join wf in db.ProjectWorkflows.AsNoTracking() on closure.AncestorId equals wf.ProjectId
            join proj in db.Projects.AsNoTracking() on closure.AncestorId equals proj.Id
            where ids.Contains(closure.DescendantId) && wf.Mode == "custom"
            select new
            {
                closure.DescendantId,
                closure.Depth,
                wf.ProjectId,
                wf.PresetKey,
                wf.DefinitionJson,
                wf.Version,
                ProjectName = proj.Name
            })
            .ToListAsync(ct);

        var nearestByDescendant = customAncestors
            .GroupBy(x => x.DescendantId)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(x => x.Depth).First());

        foreach (var pid in ids)
        {
            var own = ownRows.GetValueOrDefault(pid);
            var version = own?.Version ?? 0;
            var mode = own?.Mode ?? "inherit";
            var etag = Etag(pid, version);

            if (nearestByDescendant.TryGetValue(pid, out var hit) && hit.DefinitionJson is not null)
            {
                var def = JsonSerializer.Deserialize<WorkflowDefinition>(hit.DefinitionJson, JsonSerializerOptions.Web)
                    ?? ProjectWorkflowPresets.DefaultFourState;
                var sourceKind = hit.ProjectId == pid ? "project_custom" : "ancestor_inherited";
                result[pid] = new EffectiveProjectWorkflow(
                    pid,
                    mode,
                    hit.PresetKey,
                    sourceKind,
                    hit.ProjectId,
                    hit.ProjectName,
                    version,
                    etag,
                    def);
            }
            else
            {
                result[pid] = new EffectiveProjectWorkflow(
                    pid,
                    mode,
                    ProjectWorkflowPresets.DefaultFourStateKey,
                    "platform_default",
                    null,
                    null,
                    version,
                    etag,
                    ProjectWorkflowPresets.DefaultFourState);
            }
        }

        return result;
    }

    public static bool CanExecuteTransition(
        WorkflowTransitionDefinition edge,
        Guid actorId,
        bool isPlatformAdmin,
        WorkspaceRole projectRole,
        Guid? assigneeId)
    {
        if (projectRole < WorkspaceRole.ReadWrite)
            return false;

        foreach (var role in edge.AllowedRoles)
        {
            if (role == "any_writer" && projectRole >= WorkspaceRole.ReadWrite)
                return true;
            if (role == "assignee_only" && actorId == assigneeId)
                return true;
            if (role == "project_admin" && projectRole >= WorkspaceRole.Admin)
                return true;
            if (role == "project_owner" && projectRole == WorkspaceRole.Owner)
                return true;
            if (role == "platform_admin" && isPlatformAdmin)
                return true;
        }
        return false;
    }

    public static AllowedTransitionView[] ComputeAllowedTransitions(
        EffectiveProjectWorkflow workflow,
        string currentStatus,
        Guid actorId,
        bool isPlatformAdmin,
        WorkspaceRole projectRole,
        Guid? assigneeId)
    {
        if (projectRole < WorkspaceRole.ReadWrite)
            return [];

        var states = workflow.Definition.States.ToDictionary(s => s.Key, StringComparer.Ordinal);
        return workflow.Definition.Transitions
            .Where(t => string.Equals(t.From, currentStatus, StringComparison.Ordinal)
                && CanExecuteTransition(t, actorId, isPlatformAdmin, projectRole, assigneeId))
            .Select(t =>
            {
                var target = states[t.To];
                return new AllowedTransitionView(target.Key, target.Name, target.Category, target.Color, t.RequireNote, t.Label);
            })
            .OrderBy(t => states[t.To].SortOrder)
            .ThenBy(t => t.To, StringComparer.Ordinal)
            .ToArray();
    }

    public static ProjectWorkflowSummaryView ToSummary(EffectiveProjectWorkflow wf) =>
        new(wf.Mode, wf.SourceKind, wf.SourceProjectId, wf.Definition.InitialStatus, wf.Definition.States);
}
