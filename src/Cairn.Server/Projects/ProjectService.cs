using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Cairn.Server.AgentInstructions;
using Cairn.Server.Tasks;
using Cairn.Server.Data;
using Cairn.Server.Identity;
using Cairn.Server.Indexing;
using Cairn.Server.Mcp;
using Cairn.Server.Sites;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Projects;

public sealed partial class ProjectService(CairnDbContext db, ProjectAccessService access, TimeProvider clock,
    CanonicalUrlBuilder urls, ResourceAgentInstructionService instructions, ProjectWorkflowResolver? workflows = null,
    SearchDocumentWriter? searchDocs = null)
{
    private ProjectWorkflowResolver Workflows => workflows ?? new ProjectWorkflowResolver(db);
    private SearchDocumentWriter SearchDocs => searchDocs ?? new SearchDocumentWriter(db, CjkBigramSearchTokenizer.Default);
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
                ? new TrackingException(403, "owner_only", message: "仅项目所有者可执行此操作。")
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

    public sealed record ProjectTreeResponse(bool NotModified, string Etag, ProjectTreeView? Tree);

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

    public Task<ProjectTreeResponse> TreeWithEtagAsync(RequestSourceAttribution source, CancellationToken ct,
        bool? browserSession = null, bool includeAgentInstructions = false, Func<string, bool>? matchesIfNoneMatch = null) =>
        ReadAsync(async () =>
        {
            var browser = browserSession ?? source.Channel == "web";
            var canCreateTopLevel = await IsAdminAsync(source.ActorId, ct);
            var canBrowseDirectory = false;
            var meta = await LoadNodeMetadataAsync(source, null, browser, includeAgentInstructions, canBrowseDirectory, ct);
            var openCountsByProject = await LoadOpenTaskCountsAsync(meta.VisibleIds, ct);
            var etag = ComputeTreeEtag(canCreateTopLevel, canBrowseDirectory, includeAgentInstructions, Url("/"), meta, openCountsByProject);
            if (matchesIfNoneMatch is not null && matchesIfNoneMatch(etag))
                return new ProjectTreeResponse(true, etag, null);

            var (nodes, totalOpenTaskCount) = await FinalizeNodesAsync(
                meta, null, includeAgentInstructions, canBrowseDirectory, ct, openCountsByProject);
            return new ProjectTreeResponse(false, etag, new ProjectTreeView(canCreateTopLevel, nodes, totalOpenTaskCount));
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
        var meta = await LoadNodeMetadataAsync(source, projectId, browser, includeAgentInstructions, canBrowseDirectory, ct);
        return await FinalizeNodesAsync(meta, projectId, includeAgentInstructions, canBrowseDirectory, ct);
    }

    private sealed record SelectedProjectRow(Project Project, string OwnerDisplayName, Guid? ParentId, WorkspaceRole Role);
    private sealed record NameOnlyProjectRow(Guid Id, Guid? ParentId, string Name);
    private sealed record NodeMetadata(
        Guid[] VisibleIds,
        Guid[] SelectedIds,
        List<SelectedProjectRow> Projects,
        ILookup<Guid, ProjectResource> WorkspaceViews,
        ILookup<Guid, ProjectResource> SiteViews,
        Dictionary<Guid, AgentInstructionSummary> OwnRules,
        HashSet<Guid> InheritedRules,
        HashSet<Guid> HiddenAncestorNodes,
        List<NameOnlyProjectRow> NameOnlyRows);

    private async Task<NodeMetadata> LoadNodeMetadataAsync(RequestSourceAttribution source, Guid? projectId,
        bool browser, bool includeAgentInstructions, bool canBrowseDirectory, CancellationToken ct)
    {
        var actor = source.ActorId;
        var includeDirectory = projectId is null && canBrowseDirectory;
        // Materialize effective project roles once instead of repeating visibility subqueries per role level.
        var visibleRoles = await access.ProjectRolesAsync(actor, ct);
        var visibleIds = visibleRoles.Keys.ToArray();
        var selectedIds = projectId is Guid pid
            ? (visibleRoles.ContainsKey(pid) ? new[] { pid } : [])
            : visibleIds;

        var projects = new List<SelectedProjectRow>();
        ILookup<Guid, ProjectResource> workspaceViews = Enumerable.Empty<ProjectResource>().ToLookup(_ => Guid.Empty);
        ILookup<Guid, ProjectResource> siteViews = Enumerable.Empty<ProjectResource>().ToLookup(_ => Guid.Empty);
        Dictionary<Guid, AgentInstructionSummary> ownRules = [];
        HashSet<Guid> inheritedRules = [];
        HashSet<Guid> hiddenAncestorNodes = [];

        if (selectedIds.Length > 0)
        {
            var people = db.Owners.WithDisplayNames();
            var rawProjects = await db.Projects.AsNoTracking()
                .Where(p => selectedIds.Contains(p.Id))
                .OrderBy(p => p.Name).ThenBy(p => p.Id)
                .Select(p => new
                {
                    Project = p,
                    OwnerDisplayName = people.Where(u => u.Id == p.OwnerUserId)
                        .Select(u => u.DisplayName).FirstOrDefault() ?? UserDisplayNames.Unknown
                })
                .ToListAsync(ct);

            projects = rawProjects.Select(item =>
            {
                var p = item.Project;
                var parentId = includeDirectory || (p.ParentId is Guid parent && visibleRoles.ContainsKey(parent))
                    ? p.ParentId
                    : null;
                return new SelectedProjectRow(p, item.OwnerDisplayName, parentId, visibleRoles[p.Id]);
            }).ToList();

            var paths = db.ProjectClosures.AsNoTracking().Where(path => selectedIds.Contains(path.DescendantId));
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
            Dictionary<Guid, AgentInstructionSummary> workspaceRules = [];
            Dictionary<Guid, AgentInstructionSummary> siteRules = [];
            if (includeAgentInstructions)
            {
                workspaceRules = await instructions.SummariesAsync(AgentResourceKind.Workspace, BoundIds(workspaces), actor, browser, ct);
                siteRules = await instructions.SummariesAsync(AgentResourceKind.Site, BoundIds(sites), actor, browser, ct);
                ownRules = await instructions.SummariesAsync(AgentResourceKind.Project, selectedIds, actor, browser, ct);
                inheritedRules = (await instructions.ProjectsWithInheritedRulesAsync(selectedIds, actor, ct)).ToHashSet();
            }
            workspaceViews = ResourceViews(workspaces, "/knowledge/", workspaceRules);
            siteViews = ResourceViews(sites, "/sites/", siteRules);
            if (!projectId.HasValue)
            {
                hiddenAncestorNodes = (await db.ProjectClosures.AsNoTracking()
                    .Where(c => selectedIds.Contains(c.DescendantId) && c.Depth > 0 && !visibleIds.Contains(c.AncestorId))
                    .Select(c => c.DescendantId)
                    .Distinct()
                    .ToListAsync(ct)).ToHashSet();
            }
        }

        List<NameOnlyProjectRow> nameOnlyRows = [];
        if (includeDirectory)
        {
            nameOnlyRows = await db.Projects.AsNoTracking()
                .Where(p => p.ArchivedAt == null
                    && !db.ProjectClosures.Any(c => c.DescendantId == p.Id
                        && db.Projects.Any(a => a.Id == c.AncestorId && a.ArchivedAt != null))
                    && !visibleIds.Contains(p.Id))
                .OrderBy(p => p.Name).ThenBy(p => p.Id)
                .Select(p => new NameOnlyProjectRow(p.Id, p.ParentId, p.Name))
                .ToListAsync(ct);
        }

        return new NodeMetadata(visibleIds, selectedIds, projects, workspaceViews, siteViews,
            ownRules, inheritedRules, hiddenAncestorNodes, nameOnlyRows);
    }

    private async Task<Dictionary<Guid, int>> LoadOpenTaskCountsAsync(Guid[] visibleIds, CancellationToken ct)
    {
        if (visibleIds.Length == 0) return [];
        return await db.ProjectTasks.AsNoTracking()
            .Where(t => (t.StatusCategory == "todo" || t.StatusCategory == "in_progress") && visibleIds.Contains(t.ProjectId))
            .GroupBy(t => t.ProjectId)
            .Select(g => new { ProjectId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.ProjectId, x => x.Count, ct);
    }

    private static string ComputeTreeEtag(
        bool canCreateTopLevel,
        bool canBrowseDirectory,
        bool includeAgentInstructions,
        string canonicalRoot,
        NodeMetadata meta,
        Dictionary<Guid, int> openCountsByProject)
    {
        var sb = new StringBuilder(512);
        sb.Append(canCreateTopLevel ? '1' : '0')
            .Append('|').Append(canBrowseDirectory ? '1' : '0')
            .Append('|').Append(includeAgentInstructions ? '1' : '0')
            .Append('|').Append(canonicalRoot.Length).Append(':').Append(canonicalRoot)
            .Append('\n');
        foreach (var item in meta.Projects)
        {
            var p = item.Project;
            var exposeVersion = !meta.HiddenAncestorNodes.Contains(p.Id);
            sb.Append("P|").Append(p.Id.ToString("N"))
                .Append('|').Append(item.ParentId?.ToString("N") ?? "-")
                .Append('|').Append((int)item.Role)
                .Append('|').Append(exposeVersion ? '1' : '0')
                .Append('|').Append(exposeVersion ? p.MetadataVersion.ToString(CultureInfo.InvariantCulture) : "0")
                .Append('|').Append(p.OwnerUserId.ToString("N"))
                .Append('|').Append(p.Name.Length).Append(':').Append(p.Name)
                .Append('|').Append(p.Description.Length).Append(':').Append(p.Description)
                .Append('|').Append(item.OwnerDisplayName.Length).Append(':').Append(item.OwnerDisplayName)
                .Append("|O:").Append(openCountsByProject.GetValueOrDefault(p.Id).ToString(CultureInfo.InvariantCulture));
            if (includeAgentInstructions)
            {
                var rule = meta.OwnRules.GetValueOrDefault(p.Id);
                sb.Append('|').Append(rule?.HasContent == true ? '1' : '0')
                    .Append('|').Append(rule?.UpdatedAt?.UtcTicks.ToString(CultureInfo.InvariantCulture) ?? "-")
                    .Append('|').Append(meta.InheritedRules.Contains(p.Id) ? '1' : '0');
            }
            foreach (var ws in meta.WorkspaceViews[p.Id])
                sb.Append("|W:").Append(ws.Id?.ToString("N") ?? "-").Append(':').Append(ws.Accessible ? '1' : '0')
                    .Append(':').Append(ws.HasAgentInstructions == true ? '1' : '0')
                    .Append(':').Append(ws.Name?.Length ?? 0).Append(':').Append(ws.Name ?? "")
                    .Append(':').Append(ws.WebUrl?.Length ?? 0).Append(':').Append(ws.WebUrl ?? "");
            foreach (var site in meta.SiteViews[p.Id])
                sb.Append("|S:").Append(site.Id?.ToString("N") ?? "-").Append(':').Append(site.Accessible ? '1' : '0')
                    .Append(':').Append(site.HasAgentInstructions == true ? '1' : '0')
                    .Append(':').Append(site.Name?.Length ?? 0).Append(':').Append(site.Name ?? "")
                    .Append(':').Append(site.WebUrl?.Length ?? 0).Append(':').Append(site.WebUrl ?? "");
            sb.Append('\n');
        }
        foreach (var node in meta.NameOnlyRows)
        {
            sb.Append("N|").Append(node.Id.ToString("N"))
                .Append('|').Append(node.ParentId?.ToString("N") ?? "-")
                .Append('|').Append(node.Name.Length).Append(':').Append(node.Name)
                .Append('\n');
        }
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
        return $"\"pt-{hash[..32]}\"";
    }

    private async Task<(List<ProjectView> Nodes, int TotalOpenTaskCount)> FinalizeNodesAsync(
        NodeMetadata meta, Guid? projectId, bool includeAgentInstructions, bool canBrowseDirectory,
        CancellationToken ct, Dictionary<Guid, int>? preloadedOpenCounts = null)
    {
        List<ProjectView> readableNodes = [];
        var totalOpenTaskCount = 0;
        if (meta.Projects.Count > 0)
        {
            var openCountsByProject = preloadedOpenCounts ?? await LoadOpenTaskCountsAsync(meta.VisibleIds, ct);
            totalOpenTaskCount = openCountsByProject.Values.Sum();

            var visibleClosures = await db.ProjectClosures.AsNoTracking()
                .Where(c => meta.SelectedIds.Contains(c.AncestorId) && meta.VisibleIds.Contains(c.DescendantId))
                .Select(c => new { c.AncestorId, c.DescendantId })
                .ToListAsync(ct);
            var subtreeOpenCounts = new Dictionary<Guid, int>(meta.SelectedIds.Length);
            foreach (var link in visibleClosures)
            {
                if (openCountsByProject.TryGetValue(link.DescendantId, out var count) && count > 0)
                    subtreeOpenCounts[link.AncestorId] = subtreeOpenCounts.GetValueOrDefault(link.AncestorId) + count;
            }

            readableNodes = meta.Projects.Select(item =>
            {
                var p = item.Project;
                var rule = meta.OwnRules.GetValueOrDefault(p.Id);
                var exposeVersion = projectId.HasValue || !meta.HiddenAncestorNodes.Contains(p.Id);
                return new ProjectView(p.Id, item.ParentId, p.Name, p.Description, p.OwnerUserId, item.OwnerDisplayName,
                    exposeVersion ? p.MetadataVersion : 0, exposeVersion ? Tag(p.MetadataVersion) : "",
                    item.Role, item.Role >= WorkspaceRole.ReadWrite, item.Role >= WorkspaceRole.Admin,
                    meta.WorkspaceViews[p.Id].ToArray(), meta.SiteViews[p.Id].ToArray(), Url($"/tasks/{p.Id}"),
                    subtreeOpenCounts.GetValueOrDefault(p.Id))
                {
                    HasAgentInstructions = includeAgentInstructions ? rule?.HasContent == true : null,
                    AgentInstructionsUpdatedAt = rule?.UpdatedAt,
                    CanEditAgentInstructions = includeAgentInstructions ? item.Role >= WorkspaceRole.Admin : null,
                    HasInheritedAgentInstructions = includeAgentInstructions ? meta.InheritedRules.Contains(p.Id) : null,
                    IsOwner = item.Role == WorkspaceRole.Owner,
                    CanArchive = item.Role == WorkspaceRole.Owner,
                    IsNameOnly = false,
                    CanCreateChild = canBrowseDirectory || item.Role >= WorkspaceRole.Admin
                };
            }).ToList();
        }

        if (meta.NameOnlyRows.Count == 0) return (readableNodes, totalOpenTaskCount);

        var nameOnlyNodes = meta.NameOnlyRows.Select(p => new ProjectView(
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
