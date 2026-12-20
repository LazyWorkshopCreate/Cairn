using System.Data;
using Cairn.Server.AgentInstructions;
using Cairn.Server.Tasks;
using Cairn.Server.Data;
using Cairn.Server.Identity;
using Cairn.Server.Mcp;
using Cairn.Server.Sites;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Projects;

public sealed partial class ProjectService(CairnDbContext db, ProjectAccessService access, TimeProvider clock,
    CanonicalUrlBuilder urls, ResourceAgentInstructionService instructions, ProjectWorkflowResolver? workflows = null)
{
    private ProjectWorkflowResolver Workflows => workflows ?? new ProjectWorkflowResolver(db);
    private string Url(string path) => urls.Build(path);
    private static string Tag(long version) => $"\"p{version}\"";
    private static TrackingException Invalid(string field) => new(422, "validation_error", field);
    private static TrackingException Missing() => new(404, "not_found");
    private static TrackingException Forbidden() => new(403, "forbidden");

    private async Task<T> ReadAsync<T>(Func<Task<T>> read, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var result = await read();
        await transaction.CommitAsync(ct);
        return result;
    }

    private Task<bool> IsAdminAsync(Guid actor, CancellationToken ct) =>
        db.Owners.AnyAsync(owner => owner.Id == actor, ct);

    private async Task RequireAdminAsync(Guid actor, Guid? projectId, CancellationToken ct)
    {
        if (projectId is null)
        {
            if (!await IsAdminAsync(actor, ct)) throw Forbidden();
            return;
        }
        var role = await access.RoleAsync(projectId.Value, actor, ct);
        if (role == WorkspaceRole.None) throw Missing();
        if (role < WorkspaceRole.Admin) throw Forbidden();
    }

    private async Task RequireOwnerAsync(Guid actor, Guid? projectId, CancellationToken ct)
    {
        if (projectId is null)
        {
            if (!await IsAdminAsync(actor, ct)) throw Forbidden();
            return;
        }
        var role = await access.RoleAsync(projectId.Value, actor, ct);
        if (role == WorkspaceRole.None) throw Missing();
        if (role != WorkspaceRole.Owner)
            throw role >= WorkspaceRole.Admin
                ? new TrackingException(403, "owner_only", message: "仅项目所有者或平台管理员可执行此操作。")
                : Forbidden();
    }

    private async Task<WorkspaceRole> RequireChildCreateAuthorizedAsync(Guid actor, Guid parentId, CancellationToken ct)
    {
        return await access.RoleAsync(parentId, actor, ct) is WorkspaceRole.Owner
            ? WorkspaceRole.Owner : throw Missing();
    }

    private IQueryable<Workspace> ReadableWorkspaces(RequestSourceAttribution source, bool? browser = null) =>
        WorkspaceAccessService.ReadableBy(db, source.ActorId);

    private IQueryable<Site> ReadableSites(RequestSourceAttribution source, bool? browser = null) =>
        SiteAccessService.ReadableBy(db, source.ActorId);

    public Task<ProjectTreeView> TreeAsync(RequestSourceAttribution source, CancellationToken ct,
        bool? browserSession = null, bool includeAgentInstructions = false) =>
        ReadAsync(async () =>
        {
            var canCreateTopLevel = await IsAdminAsync(source.ActorId, ct);
            var canBrowseDirectory = false;
            var (nodes, totalOpenTaskCount) = await NodesAsync(source, null, browserSession ?? source.Channel == "web",
                includeAgentInstructions, canBrowseDirectory, ct);
            return new ProjectTreeView(canCreateTopLevel, nodes, totalOpenTaskCount);
        }, ct);

    public Task<ProjectView> GetAsync(RequestSourceAttribution source, Guid projectId, CancellationToken ct,
        bool? browserSession = null, bool includeAgentInstructions = false) =>
        ReadAsync(async () =>
        {
            var browser = browserSession ?? source.Channel == "web";
            var canBrowseDirectory = false;
            var (nodes, _) = await NodesAsync(source, projectId, browser, includeAgentInstructions, canBrowseDirectory, ct);
            var node = nodes.SingleOrDefault() ?? throw Missing();
            if (includeAgentInstructions)
            {
                var rule = await instructions.GetVisibleAsync(AgentResourceKind.Project, projectId, source.ActorId, browser, ct);
                node = node with { AgentInstructions = rule };
            }
            var workflow = ProjectWorkflowResolver.ToSummary(await Workflows.ResolveAsync(projectId, ct));
            return node with { Workflow = workflow };
        }, ct);

    private async Task<(List<ProjectView> Nodes, int TotalOpenTaskCount)> NodesAsync(RequestSourceAttribution source, Guid? projectId,
        bool browser, bool includeAgentInstructions, bool canBrowseDirectory, CancellationToken ct)
    {
        var actor = source.ActorId;
        var includeDirectory = projectId is null && canBrowseDirectory;
        var visible = access.ProjectsFor(actor);
        var selected = projectId is null ? visible : visible.Where(p => p.Id == projectId);
        var writable = access.ProjectsFor(actor, WorkspaceRole.ReadWrite).Select(p => p.Id);
        var admins = access.ProjectsFor(actor, WorkspaceRole.Admin).Select(p => p.Id);
        var owners = access.ProjectsFor(actor, WorkspaceRole.Owner).Select(p => p.Id);
        var people = db.Owners.WithDisplayNames();
        var projects = await selected.OrderBy(p => p.Name).ThenBy(p => p.Id).Select(p => new
        {
            Project = p,
            OwnerDisplayName = people.Where(u => u.Id == p.OwnerUserId)
                .Select(u => u.DisplayName).FirstOrDefault() ?? UserDisplayNames.Unknown,
            ParentId = includeDirectory || visible.Any(parent => parent.Id == p.ParentId) ? p.ParentId : null,
            Role = owners.Contains(p.Id) ? WorkspaceRole.Owner
                : admins.Contains(p.Id) ? WorkspaceRole.Admin
                : writable.Contains(p.Id) ? WorkspaceRole.ReadWrite : WorkspaceRole.ReadOnly
        }).ToListAsync(ct);

        List<ProjectView> readableNodes = [];
        var totalOpenTaskCount = 0;
        if (projects.Count > 0)
        {
            var visibleIds = visible.Select(p => p.Id);
            var openCountsByProject = await db.ProjectTasks.AsNoTracking()
                .Where(t => (t.StatusCategory == "todo" || t.StatusCategory == "in_progress") && visibleIds.Contains(t.ProjectId))
                .GroupBy(t => t.ProjectId)
                .Select(g => new { ProjectId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.ProjectId, x => x.Count, ct);
            totalOpenTaskCount = openCountsByProject.Values.Sum();

            var selectedIds = projects.Select(item => item.Project.Id).ToArray();
            var visibleClosures = await db.ProjectClosures.AsNoTracking()
                .Where(c => selectedIds.Contains(c.AncestorId) && visibleIds.Contains(c.DescendantId))
                .Select(c => new { c.AncestorId, c.DescendantId })
                .ToListAsync(ct);
            var subtreeOpenCounts = new Dictionary<Guid, int>(selectedIds.Length);
            foreach (var link in visibleClosures)
            {
                if (openCountsByProject.TryGetValue(link.DescendantId, out var count) && count > 0)
                    subtreeOpenCounts[link.AncestorId] = subtreeOpenCounts.GetValueOrDefault(link.AncestorId) + count;
            }

            var paths = db.ProjectClosures.Where(path => selected.Any(p => p.Id == path.DescendantId));
            var workspaces = await (from path in paths
                                    join binding in db.ProjectWorkspaces on path.AncestorId equals binding.ProjectId
                                    join resource in ReadableWorkspaces(source, browser) on binding.WorkspaceId equals resource.Id into readable
                                    from resource in readable.DefaultIfEmpty()
                                    select new BoundResource(path.DescendantId, binding.WorkspaceId, resource == null ? null : resource.Name))
                .Distinct().ToListAsync(ct);
            var sites = await (from path in paths
                               join binding in db.ProjectSites on path.AncestorId equals binding.ProjectId
                               join resource in ReadableSites(source, browser) on binding.SiteId equals resource.Id into readable
                               from resource in readable.DefaultIfEmpty()
                               select new BoundResource(path.DescendantId, binding.SiteId, resource == null ? null : resource.Title))
                .Distinct().ToListAsync(ct);
            {
                workspaces.RemoveAll(row => row.Name is null);
                sites.RemoveAll(row => row.Name is null);
            }
            Dictionary<Guid, AgentInstructionSummary> ownRules = [];
            Dictionary<Guid, AgentInstructionSummary> workspaceRules = [];
            Dictionary<Guid, AgentInstructionSummary> siteRules = [];
            HashSet<Guid> inheritedRules = [];
            if (includeAgentInstructions)
            {
                workspaceRules = await instructions.SummariesAsync(AgentResourceKind.Workspace, BoundIds(workspaces), actor, browser, ct);
                siteRules = await instructions.SummariesAsync(AgentResourceKind.Site, BoundIds(sites), actor, browser, ct);
                ownRules = await instructions.SummariesAsync(AgentResourceKind.Project, selectedIds, actor, browser, ct);
                inheritedRules = (await instructions.ProjectsWithInheritedRulesAsync(selectedIds, actor, ct)).ToHashSet();
            }
            var workspaceViews = ResourceViews(workspaces, "/knowledge/", workspaceRules);
            var siteViews = ResourceViews(sites, "/sites/", siteRules);
            HashSet<Guid> hiddenAncestorNodes = [];
            if (!projectId.HasValue)
            {
                hiddenAncestorNodes = (await db.ProjectClosures.AsNoTracking()
                    .Where(c => selectedIds.Contains(c.DescendantId) && c.Depth > 0 && !visibleIds.Contains(c.AncestorId))
                    .Select(c => c.DescendantId)
                    .Distinct()
                    .ToListAsync(ct)).ToHashSet();
            }
            readableNodes = projects.Select(item =>
            {
                var p = item.Project;
                var rule = ownRules.GetValueOrDefault(p.Id);
                var exposeVersion = projectId.HasValue || !hiddenAncestorNodes.Contains(p.Id);
                return new ProjectView(p.Id, item.ParentId, p.Name, p.Description, p.OwnerUserId, item.OwnerDisplayName,
                    exposeVersion ? p.MetadataVersion : 0, exposeVersion ? Tag(p.MetadataVersion) : "",
                    item.Role, item.Role >= WorkspaceRole.ReadWrite, item.Role >= WorkspaceRole.Admin,
                    workspaceViews[p.Id].ToArray(), siteViews[p.Id].ToArray(), Url($"/tasks/{p.Id}"),
                    subtreeOpenCounts.GetValueOrDefault(p.Id))
                {
                    HasAgentInstructions = includeAgentInstructions ? rule?.HasContent == true : null,
                    AgentInstructionsUpdatedAt = rule?.UpdatedAt,
                    CanEditAgentInstructions = includeAgentInstructions ? item.Role >= WorkspaceRole.Admin : null,
                    HasInheritedAgentInstructions = includeAgentInstructions ? inheritedRules.Contains(p.Id) : null,
                    IsOwner = item.Role == WorkspaceRole.Owner,
                    CanArchive = item.Role == WorkspaceRole.Owner,
                    IsNameOnly = false,
                    CanCreateChild = canBrowseDirectory || item.Role >= WorkspaceRole.Admin
                };
            }).ToList();
        }

        if (!includeDirectory) return (readableNodes, totalOpenTaskCount);

        var readableIds = projects.Select(item => item.Project.Id).ToHashSet();
        var nameOnlyRows = await db.Projects.AsNoTracking()
            .Where(p => p.ArchivedAt == null
                && !db.ProjectClosures.Any(c => c.DescendantId == p.Id
                    && db.Projects.Any(a => a.Id == c.AncestorId && a.ArchivedAt != null))
                && !readableIds.Contains(p.Id))
            .OrderBy(p => p.Name).ThenBy(p => p.Id)
            .Select(p => new { p.Id, p.ParentId, p.Name })
            .ToListAsync(ct);
        if (nameOnlyRows.Count == 0) return (readableNodes, totalOpenTaskCount);

        var nameOnlyNodes = nameOnlyRows.Select(p => new ProjectView(
            p.Id, p.ParentId, p.Name, "", Guid.Empty, "", 0, "",
            WorkspaceRole.None, false, false, [], [], Url($"/tasks/{p.Id}"),
            OpenTaskCount: null)
        {
            IsNameOnly = true,
            CanCreateChild = true
        });
        var merged = readableNodes.Concat(nameOnlyNodes)
            .OrderBy(n => n.Name, StringComparer.Ordinal).ThenBy(n => n.Id).ToList();
        return (merged, totalOpenTaskCount);
    }

    private sealed record BoundResource(Guid ProjectId, Guid ResourceId, string? Name);
    private static Guid[] BoundIds(List<BoundResource> bindings) =>
        bindings.Where(binding => binding.Name is not null).Select(binding => binding.ResourceId).Distinct().ToArray();

    private ILookup<Guid, ProjectResource> ResourceViews(List<BoundResource> bindings, string prefix,
        Dictionary<Guid, AgentInstructionSummary> summaries) =>
        bindings.OrderBy(r => r.Name, StringComparer.Ordinal).ThenBy(r => r.ResourceId).ToLookup(r => r.ProjectId,
            r => r.Name is null ? new ProjectResource(null, null, false, null)
                : new ProjectResource(r.ResourceId, r.Name, true, Url(prefix + r.ResourceId))
                {
                    HasAgentInstructions = summaries.GetValueOrDefault(r.ResourceId)?.HasContent
                });

    public Task<LinkableResources> LinkableResourcesAsync(RequestSourceAttribution source, Guid? projectId,
        Guid? parentId, CancellationToken ct) => ReadAsync(async () =>
    {
        if (projectId.HasValue && parentId.HasValue) throw new TrackingException(400, "invalid_scope", "parentId");
        var scope = projectId ?? parentId;
        var hideInherited = false;
        if (projectId is null && parentId is { } pid)
        {
            var parentRole = await RequireChildCreateAuthorizedAsync(source.ActorId, pid, ct);
            hideInherited = parentRole == WorkspaceRole.None;
        }
        else
        {
            await RequireAdminAsync(source.ActorId, scope, ct);
        }
        var paths = hideInherited
            ? db.ProjectClosures.Where(_ => false)
            : db.ProjectClosures.Where(path => path.DescendantId == scope && (parentId != null || path.Depth > 0));
        var workspaces = await ReadableWorkspaces(source).OrderBy(w => w.Name).ThenBy(w => w.Id)
            .Select(w => new { w.Id, w.Name, Inherited = db.ProjectWorkspaces.Any(b => b.WorkspaceId == w.Id
                && paths.Any(path => path.AncestorId == b.ProjectId)) }).ToListAsync(ct);
        var sites = await ReadableSites(source).OrderBy(s => s.Title).ThenBy(s => s.Id)
            .Select(s => new { s.Id, s.Title, Inherited = db.ProjectSites.Any(b => b.SiteId == s.Id
                && paths.Any(path => path.AncestorId == b.ProjectId)) }).ToListAsync(ct);
        return new LinkableResources(workspaces.Select(w => new ProjectResource(w.Id, w.Name, true, Url($"/knowledge/{w.Id}"))).ToArray(),
            sites.Select(s => new ProjectResource(s.Id, s.Title, true, Url($"/sites/{s.Id}"))).ToArray(),
            workspaces.Where(w => w.Inherited).Select(w => w.Id).ToArray(), sites.Where(s => s.Inherited).Select(s => s.Id).ToArray());
    }, ct);

    public Task<List<ProjectTarget>> DocumentTargetsAsync(RequestSourceAttribution source, Guid? workspaceId,
        CancellationToken ct) => ReadAsync(async () =>
    {
        if (workspaceId != null && !await ReadableWorkspaces(source).AnyAsync(w => w.Id == workspaceId, ct))
            throw Missing();
        var targets = await access.ProjectsFor(source.ActorId, WorkspaceRole.ReadWrite).Select(p => new
        {
            p.Id, p.Name, Recommended = workspaceId != null && db.ProjectClosures.Any(path => path.DescendantId == p.Id
                && db.ProjectWorkspaces.Any(b => b.ProjectId == path.AncestorId && b.WorkspaceId == workspaceId))
        }).OrderByDescending(p => p.Recommended).ThenBy(p => p.Name).ThenBy(p => p.Id).ToListAsync(ct);
        return targets.Select(p => new ProjectTarget(p.Id, p.Name, p.Recommended, Url($"/tasks/{p.Id}"))).ToList();
    }, ct);
}
