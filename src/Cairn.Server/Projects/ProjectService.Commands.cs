using System.Text;
using Cairn.Server.Identity;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Projects;

public sealed partial class ProjectService
{
    public Task<ProjectWriteResult> CreateAsync(RequestSourceAttribution source, CreateProjectRequest request, CancellationToken ct) =>
        CommandAsync(source, "create", request.ParentId, request.ClientRequestId, null, () => new
        {
            Name = Name(request.Name), Description = Description(request.Description ?? ""),
            Workspaces = Ids(request.WorkspaceIds), Sites = Ids(request.SiteIds)
        }, async (_, token) =>
        {
            var name = Name(request.Name);
            await RequireUniqueNameAsync(request.ParentId, null, name, token);
            var project = new Project
            {
                Name = name, NormalizedName = name.ToUpperInvariant(), Description = Description(request.Description ?? ""),
                ParentId = request.ParentId, OwnerUserId = source.ActorId, CreatedBy = source.ActorId,
                CreatedAt = clock.GetUtcNow(), UpdatedAt = clock.GetUtcNow()
            };
            var ancestors = await db.ProjectClosures.AsNoTracking().Where(path => path.DescendantId == request.ParentId)
                .ToListAsync(token);
            if (ancestors.Any(path => path.Depth >= 15)) throw Invalid("parentId");
            db.Projects.Add(project);
            db.ProjectClosures.AddRange(ancestors.Select(path => new ProjectClosure
            {
                AncestorId = path.AncestorId, DescendantId = project.Id, Depth = path.Depth + 1
            }));
            db.ProjectClosures.Add(new ProjectClosure { AncestorId = project.Id, DescendantId = project.Id, Depth = 0 });
            await ChangeLinksAsync(source, project.Id, Ids(request.WorkspaceIds), [], Ids(request.SiteIds), [], token);
            await db.SaveChangesAsync(token);
            await SearchDocs.UpsertProjectAsync(project.Id, token);
            return project;
        }, ct);

    public Task<ProjectWriteResult> UpdateAsync(RequestSourceAttribution source, Guid projectId, string? ifMatch,
        UpdateProjectRequest request, CancellationToken ct) =>
        CommandAsync(source, "update", projectId, request.ClientRequestId, ifMatch, () => new
        {
            Name = request.Name is null ? null : Name(request.Name),
            Description = request.Description is null ? null : Description(request.Description),
            AddWorkspaces = Ids(request.AddWorkspaceIds),
            RemoveWorkspaces = Ids(request.RemoveWorkspaceIds), AddSites = Ids(request.AddSiteIds), RemoveSites = Ids(request.RemoveSiteIds)
        }, async (existing, token) =>
        {
            var project = existing!;
            var name = request.Name is null ? project.Name : Name(request.Name);
            var nameChanged = project.Name != name;
            var description = request.Description is null ? project.Description : Description(request.Description);
            var metadataChanged = nameChanged || project.Description != description;
            if (nameChanged) await RequireUniqueNameAsync(project.ParentId, projectId, name, token);
            project.Name = name;
            project.NormalizedName = name.ToUpperInvariant();
            project.Description = description;
            var linksChanged = await ChangeLinksAsync(source, projectId, Ids(request.AddWorkspaceIds),
                Ids(request.RemoveWorkspaceIds), Ids(request.AddSiteIds), Ids(request.RemoveSiteIds), token);
            if (!metadataChanged && !linksChanged) throw new TrackingException(422, "no_changes");
            project.MetadataVersion++;
            project.UpdatedAt = clock.GetUtcNow();
            if (metadataChanged)
            {
                await db.SaveChangesAsync(token);
                if (nameChanged)
                    await SearchDocs.RefreshProjectSubtreePathsAsync(projectId, token);
                else
                    await SearchDocs.UpsertProjectAsync(projectId, token);
            }
            return project;
        }, ct);

    public Task<ProjectWriteResult> ArchiveAsync(RequestSourceAttribution source, Guid projectId, string? ifMatch,
        ArchiveProjectRequest request, CancellationToken ct) =>
        CommandAsync(source, "archive", projectId, request.ClientRequestId, ifMatch, () => new { },
            async (existing, token) =>
            {
                if (await db.Projects.AnyAsync(p => p.ParentId == projectId && p.ArchivedAt == null, token)
                    || await db.ProjectTasks.AnyAsync(t => t.ProjectId == projectId, token)
                    || await db.ProjectRequirements.AnyAsync(r => r.ProjectId == projectId
                        && (r.Status == "draft" || r.Status == "active"), token)
                    || await db.SoftwareReleases.AnyAsync(r => r.ProjectId == projectId && r.VoidedAt == null, token)
                    || await db.AnalyticsReports.AnyAsync(r => r.ProjectId == projectId, token)
                    || await db.AnalyticsDashboards.AnyAsync(d => d.ProjectId == projectId, token))
                    throw new TrackingException(409, "project_not_empty");
                var project = existing!;
                var now = clock.GetUtcNow();
                project.ArchivedAt = project.UpdatedAt = now;
                project.MetadataVersion++;
                await db.TaskAttachments
                    .Where(a => a.ProjectId == projectId && a.ScopeKind == "staged")
                    .ExecuteUpdateAsync(s => s.SetProperty(a => a.ExpiresAt, now), token);
                await db.SaveChangesAsync(token);
                await SearchDocs.DeleteProjectSubtreeAsync(projectId, token);
                return project;
            }, ct);

    private Task<ProjectWriteResult> CommandAsync(RequestSourceAttribution source, string operation, Guid? target,
        Guid requestId, string? ifMatch, Func<object> canonicalCommand, Func<Project?, CancellationToken, Task<Project>> apply,
        CancellationToken ct) => TrackingWrite.ExecuteAsync(db, async token =>
    {
        var receipt = await db.ProjectCommandReceipts.AsNoTracking()
            .SingleOrDefaultAsync(r => r.ActorId == source.ActorId && r.ClientRequestId == requestId, token);
        var archivedReplay = operation == "archive" && receipt is { Operation: "archive" }
            && receipt.TargetId == target && await CanReplayArchivedAsync(source.ActorId, receipt.ProjectId, token);
        var isOwnerCommand = operation == "archive";
        if (!archivedReplay)
        {
            if (operation == "create" && target is { } parentId)
                await RequireChildCreateAuthorizedAsync(source.ActorId, parentId, token);
            else if (isOwnerCommand) await RequireOwnerAsync(source.ActorId, target, token);
            else await RequireAdminAsync(source.ActorId, target, token);
        }
        if (requestId == Guid.Empty) throw Invalid("clientRequestId");
        var creating = operation == "create";
        if (!creating && string.IsNullOrWhiteSpace(ifMatch)) throw new TrackingException(428, "if_match_required");
        var targetId = target ?? Guid.Empty;
        var hash = TrackingWrite.IntentHash(operation, targetId, canonicalCommand());
        if (receipt is not null)
        {
            if (receipt.IntentHash != hash) throw new TrackingException(409, "request_id_reused", "clientRequestId");
            if (creating && receipt.Operation == "create")
            {
                var visible = target is null && receipt.TargetId == Guid.Empty
                    ? db.Projects.Where(p => p.ArchivedAt == null)
                    : access.ProjectsFor(source.ActorId);
                if (!await visible.AnyAsync(p => p.Id == receipt.ProjectId, token)) throw Missing();
            }
            return WriteResult(receipt, 200);
        }
        Project? existing = null;
        if (!creating)
        {
            existing = await db.Projects.SingleAsync(p => p.Id == targetId && p.ArchivedAt == null, token);
            if (ifMatch != Tag(existing.MetadataVersion))
                throw new TrackingException(412, "version_conflict", message: "项目版本已更新，请刷新最新状态后重试。");
        }
        var changed = await apply(existing, token);
        receipt = new ProjectCommandReceipt
        {
            ActorId = source.ActorId, ClientRequestId = requestId, Operation = operation, TargetId = targetId,
            ProjectId = changed.Id, IntentHash = hash, FirstStatusCode = (short)(creating ? 201 : 200),
            AppliedMetadataVersion = changed.MetadataVersion
        };
        db.ProjectCommandReceipts.Add(receipt);
        return WriteResult(receipt, receipt.FirstStatusCode);
    }, ct);

    private Task<bool> CanReplayArchivedAsync(Guid actor, Guid projectId, CancellationToken ct) =>
        access.ProjectsOwnedBy(actor).AnyAsync(p => p.Id == projectId && p.ArchivedAt != null, ct);

    private ProjectWriteResult WriteResult(ProjectCommandReceipt receipt, int status) =>
        new(receipt.ProjectId, receipt.AppliedMetadataVersion, Tag(receipt.AppliedMetadataVersion),
            Url($"/tasks/{receipt.ProjectId}"), status);

    private async Task RequireUniqueNameAsync(Guid? parentId, Guid? except, string name, CancellationToken ct)
    {
        var normalized = name.ToUpperInvariant();
        if (await db.Projects.AnyAsync(p => p.Id != except && p.ParentId == parentId && p.NormalizedName == normalized
                && p.ArchivedAt == null, ct))
            throw new TrackingException(409, "project_name_in_use", "name");
    }

    private async Task<bool> ChangeLinksAsync(RequestSourceAttribution source, Guid projectId, Guid[] addWorkspaces, Guid[] removeWorkspaces,
        Guid[] addSites, Guid[] removeSites, CancellationToken ct)
    {
        if (addWorkspaces.Intersect(removeWorkspaces).Any()) throw Invalid("removeWorkspaceIds");
        if (addSites.Intersect(removeSites).Any()) throw Invalid("removeSiteIds");
        if (addWorkspaces.Length != 0 && await ReadableWorkspaces(source).CountAsync(w => addWorkspaces.Contains(w.Id), ct) != addWorkspaces.Length)
            throw Invalid("workspaceIds");
        if (addSites.Length != 0 && await ReadableSites(source).CountAsync(s => addSites.Contains(s.Id), ct) != addSites.Length)
            throw Invalid("siteIds");
        var removed = removeWorkspaces.Length == 0 ? 0 : await db.ProjectWorkspaces.Where(b =>
            b.ProjectId == projectId && removeWorkspaces.Contains(b.WorkspaceId)).ExecuteDeleteAsync(ct);
        if (removeSites.Length != 0)
            removed += await db.ProjectSites.Where(b => b.ProjectId == projectId && removeSites.Contains(b.SiteId)).ExecuteDeleteAsync(ct);
        var existingWorkspaces = addWorkspaces.Length == 0 ? [] : await db.ProjectWorkspaces.Where(b =>
            b.ProjectId == projectId && addWorkspaces.Contains(b.WorkspaceId)).Select(b => b.WorkspaceId).ToArrayAsync(ct);
        var existingSites = addSites.Length == 0 ? [] : await db.ProjectSites.Where(b =>
            b.ProjectId == projectId && addSites.Contains(b.SiteId)).Select(b => b.SiteId).ToArrayAsync(ct);
        foreach (var id in addWorkspaces.Except(existingWorkspaces))
            db.ProjectWorkspaces.Add(new ProjectWorkspace { ProjectId = projectId, WorkspaceId = id });
        foreach (var id in addSites.Except(existingSites))
            db.ProjectSites.Add(new ProjectSite { ProjectId = projectId, SiteId = id });
        return removed > 0 || existingWorkspaces.Length != addWorkspaces.Length || existingSites.Length != addSites.Length;
    }

    private static string Name(string? input)
    {
        if (input is null || input.Any(char.IsControl) || input.Contains('\u2028') || input.Contains('\u2029'))
            throw Invalid("name");
        var value = input.Trim();
        if (value.Length == 0 || value.EnumerateRunes().Count() > 120) throw Invalid("name");
        return value;
    }

    private static string Description(string value)
    {
        var normalized = value.Replace("\r\n", "\n").Replace('\r', '\n');
        if (normalized.Any(c => char.IsControl(c) && c is not ('\n' or '\t'))) throw Invalid("description");
        var trimmed = normalized.Trim();
        return trimmed.EnumerateRunes().Count() <= 1000 ? trimmed : throw Invalid("description");
    }
    private static Guid[] Ids(Guid[]? values) => values?.Distinct().Order().ToArray() ?? [];
}
