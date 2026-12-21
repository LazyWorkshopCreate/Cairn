using System.Data;
using System.Text.Json;
using Cairn.Server.Data;
using Cairn.Server.Files;
using Cairn.Server.Identity;
using Cairn.Server.Mcp;
using Cairn.Server.Projects;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Tasks;

public sealed record RequirementListOptions(
    string? Status = null,
    string? Priority = null,
    Guid? OwnerId = null,
    string? Q = null,
    bool IncludeDescendants = true,
    int? Page = null,
    int? PageSize = null,
    string? Cursor = null,
    int? Limit = null);

public sealed record RequirementRollup(
    int TaskCount,
    int OpenTaskCount,
    int DoneTaskCount,
    int CanceledTaskCount,
    int OverdueTaskCount,
    decimal EstimatedPoints,
    decimal SpentPoints,
    decimal RemainingPoints,
    int CompletionPercent);

public sealed class RequirementQueryService(
    CairnDbContext db,
    ProjectAccessService access,
    TaskQueryService taskQueries,
    TaskCursor cursors,
    ShanghaiBusinessClock clock,
    TaskReferenceResolver references,
    TaskAttachmentService attachments,
    CanonicalUrlBuilder? urls = null)
{
    private sealed record OwnerView(Guid Id, string DisplayName);

    public async Task<object> ListAsync(string scope, Guid actor, RequirementListOptions options, CancellationToken ct)
    {
        var project = TaskQueryService.ParseScope(scope);
        var status = options.Status ?? "open";
        if (status is not ("open" or "all") && !RequirementValidation.IsValidStatus(status))
            throw new TrackingException(400, "invalid_status", "status");
        if (options.Priority is not null && !RequirementValidation.IsValidPriority(options.Priority))
            throw new TrackingException(400, "validation_error", "priority");
        var useCursor = options.Cursor is not null || options.Limit is not null;
        if (useCursor && (options.Page is not null || options.PageSize is not null))
            throw new TrackingException(400, "invalid_layout", options.Cursor is not null ? "cursor" : "limit");
        var page = options.Page ?? 1;
        var pageSize = options.PageSize ?? 20;
        var limit = options.Limit ?? 20;
        if (useCursor)
        {
            if (limit is < 1 or > 100) throw new TrackingException(400, "validation_error", "limit");
        }
        else
        {
            if (page < 1) throw new TrackingException(400, "validation_error", "page");
            if (pageSize is < 1 or > 100) throw new TrackingException(400, "validation_error", "pageSize");
        }

        var today = clock.Today;
        var origin = urls?.Origin ?? "";

        await using var read = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var projects = access.ProjectsFor(actor);
        if (project is Guid pid)
        {
            if (!await projects.AnyAsync(p => p.Id == pid, ct))
                throw new TrackingException(404, "not_found");
            projects = options.IncludeDescendants
                ? projects.Where(p => db.ProjectClosures.Any(c => c.AncestorId == pid && c.DescendantId == p.Id))
                : projects.Where(p => p.Id == pid);
        }
        var visibleIds = projects.Select(p => p.Id);

        var query = from req in db.ProjectRequirements.AsNoTracking()
                    join proj in db.Projects on req.ProjectId equals proj.Id
                    where visibleIds.Contains(req.ProjectId)
                    select new
                    {
                        req.Id,
                        req.ProjectId,
                        ProjectName = proj.Name,
                        req.Title,
                        req.Status,
                        req.Priority,
                        req.TargetDate,
                        req.TagsJson,
                        req.CreatedAt,
                        req.UpdatedAt,
                        req.ClosedAt,
                        req.Version
                    };

        if (status == "open")
            query = query.Where(r => r.Status == "draft" || r.Status == "active");
        else if (status != "all")
            query = query.Where(r => r.Status == status);

        if (options.Priority is not null)
            query = query.Where(r => r.Priority == options.Priority);
        if (options.OwnerId is Guid ownerId)
            query = query.Where(r => db.RequirementOwners.Any(owner => owner.RequirementId == r.Id && owner.UserId == ownerId));

        var keyword = options.Q?.Trim();
        if (!string.IsNullOrEmpty(keyword))
        {
            if (keyword.Length > 100)
                throw new TrackingException(400, "validation_error", "q");
            var pattern = TrackingSearch.ContainsPattern(keyword);
            query = query.Where(r => EF.Functions.ILike(r.Title, pattern, "\\"));
        }

        var totalCount = 0;
        string? nextCursor = null;
        var hasMore = false;
        var ordered = query
            .OrderByDescending(r => r.UpdatedAt)
            .ThenBy(r => r.Id);
        var rows = new List<(Guid Id, Guid ProjectId, string ProjectName, string Title, string Status,
            string Priority, DateOnly? TargetDate, string TagsJson, DateTimeOffset CreatedAt,
            DateTimeOffset UpdatedAt, DateTimeOffset? ClosedAt, long Version)>();

        if (useCursor)
        {
            var cursorContext = TrackingWrite.IntentHash("requirements", actor, new
            {
                project,
                options.IncludeDescendants,
                status,
                options.Priority,
                options.OwnerId,
                keyword
            });
            var decoded = cursors.Decode(options.Cursor, cursorContext);
            var cursorQuery = query;
            if (decoded is not null)
            {
                var at = decoded.RegisteredAt ?? throw new TrackingException(400, "invalid_cursor", "cursor");
                cursorQuery = cursorQuery.Where(r => r.UpdatedAt < at || (r.UpdatedAt == at && r.Id.CompareTo(decoded.Id) > 0));
            }
            var pageRows = await cursorQuery
                .OrderByDescending(r => r.UpdatedAt)
                .ThenBy(r => r.Id)
                .Take(limit + 1)
                .ToListAsync(ct);
            if (pageRows.Count > limit)
            {
                pageRows.RemoveAt(limit);
                hasMore = true;
                var last = pageRows[^1];
                nextCursor = cursors.Encode(new TaskPagePosition(cursorContext, last.Id, RegisteredAt: last.UpdatedAt));
            }
            rows.AddRange(pageRows.Select(r => (r.Id, r.ProjectId, r.ProjectName, r.Title, r.Status,
                r.Priority, r.TargetDate, r.TagsJson, r.CreatedAt, r.UpdatedAt, r.ClosedAt, r.Version)));
        }
        else
        {
            totalCount = await query.CountAsync(ct);
            if (totalCount > 0)
            {
                var pageRows = await ordered
                    .Skip((page - 1) * pageSize)
                    .Take(pageSize)
                    .ToListAsync(ct);
                rows.AddRange(pageRows.Select(r => (r.Id, r.ProjectId, r.ProjectName, r.Title, r.Status,
                    r.Priority, r.TargetDate, r.TagsJson, r.CreatedAt, r.UpdatedAt, r.ClosedAt, r.Version)));
            }
        }

        var reqIds = rows.Select(r => r.Id).ToArray();
        var ownersByRequirement = await LoadOwnersAsync(reqIds, ct);
        var attachmentCounts = await attachments.CountActiveByRequirementAsync(reqIds, ct);
        var rollups = await ComputeRollupsAsync(reqIds, today, ct);
        var canCreateRequirement = await access.ProjectsFor(actor, WorkspaceRole.ReadWrite)
            .AnyAsync(p => project == null || p.Id == project, ct);
        var ungroupedTaskCount = await db.ProjectTasks.AsNoTracking()
            .CountAsync(t => visibleIds.Contains(t.ProjectId) && t.RequirementId == null, ct);

        await read.CommitAsync(ct);

        var items = rows.Select(r =>
        {
            var rollup = rollups.GetValueOrDefault(r.Id, EmptyRollup);
            var owners = ownersByRequirement[r.Id].ToArray();
            return new
            {
                requirementId = r.Id,
                r.ProjectId,
                r.ProjectName,
                r.Title,
                r.Status,
                r.Priority,
                ownerId = owners.FirstOrDefault()?.Id,
                ownerDisplayName = owners.FirstOrDefault()?.DisplayName ?? UserDisplayNames.Unassigned,
                ownerIds = owners.Select(owner => owner.Id).ToArray(),
                owners,
                r.TargetDate,
                tags = DeserializeTags(r.TagsJson),
                r.CreatedAt,
                r.UpdatedAt,
                r.ClosedAt,
                r.Version,
                attachmentCount = attachmentCounts.GetValueOrDefault(r.Id),
                etag = RequirementCommandService.Etag(r.Id, r.Version),
                webUrl = $"{origin}/tasks/{r.ProjectId:D}/requirements/{r.Id:D}",
                rollup.TaskCount,
                rollup.OpenTaskCount,
                rollup.DoneTaskCount,
                rollup.CanceledTaskCount,
                rollup.OverdueTaskCount,
                rollup.EstimatedPoints,
                rollup.SpentPoints,
                rollup.RemainingPoints,
                rollup.CompletionPercent
            };
        }).ToArray();

        if (useCursor)
        {
            return new
            {
                items,
                nextCursor,
                hasMore,
                limit,
                ungroupedTaskCount,
                canCreateRequirement
            };
        }

        return new
        {
            items,
            totalCount,
            page,
            pageSize,
            ungroupedTaskCount,
            canCreateRequirement
        };
    }

    public async Task<object> DetailAsync(Guid projectId, Guid requirementId, Guid actor, CancellationToken ct)
    {
        var today = clock.Today;
        var origin = urls?.Origin ?? "";

        await using var read = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var role = await access.RoleAsync(projectId, actor, ct);
        if (role == WorkspaceRole.None)
            throw new TrackingException(404, "not_found");

        var req = await db.ProjectRequirements.AsNoTracking()
            .SingleOrDefaultAsync(r => r.Id == requirementId && r.ProjectId == projectId, ct)
            ?? throw new TrackingException(404, "not_found");
        var projectName = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => p.Name)
            .SingleAsync(ct);

        var owners = (await LoadOwnersAsync([req.Id], ct))[req.Id].ToArray();
        var userIds = new List<Guid> { req.CreatedBy };
        if (req.ClosedBy is Guid closedBy) userIds.Add(closedBy);
        var people = await db.Owners.WithDisplayNames()
            .Where(u => userIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);

        var rollups = await ComputeRollupsAsync([requirementId], today, ct);
        var rollup = rollups.GetValueOrDefault(requirementId, EmptyRollup);

        var refRows = await db.RequirementReferences.AsNoTracking()
            .Where(r => r.RequirementId == requirementId && r.ProjectId == projectId)
            .OrderBy(r => r.AddedAt).ThenBy(r => r.Id)
            .ToListAsync(ct);

        var docRefs = await ProjectDocRefsAsync(refRows, actor, origin, ct);
        var attachmentViews = await attachments.ListRequirementAttachmentsAsync(projectId, requirementId, actor, ct);
        // Reuse TaskQueryService inside the same RepeatableRead transaction so rollup and child tasks share one snapshot.
        var childTasks = await taskQueries.ListForAuthorizedRequirementInTransactionAsync(projectId, requirementId, today, ct);
        await read.CommitAsync(ct);

        return new
        {
            requirementId = req.Id,
            req.ProjectId,
            projectName,
            req.Title,
            req.Description,
            req.DescriptionFormat,
            req.Status,
            req.Priority,
            ownerId = owners.FirstOrDefault()?.Id,
            ownerDisplayName = owners.FirstOrDefault()?.DisplayName ?? UserDisplayNames.Unassigned,
            ownerIds = owners.Select(owner => owner.Id).ToArray(),
            owners,
            req.TargetDate,
            tags = DeserializeTags(req.TagsJson),
            req.CreatedBy,
            createdByDisplayName = people.GetValueOrDefault(req.CreatedBy, UserDisplayNames.Unknown),
            req.CreatedAt,
            req.UpdatedAt,
            req.ClosedAt,
            req.ClosedBy,
            closedByDisplayName = req.ClosedBy is Guid cid ? people.GetValueOrDefault(cid, UserDisplayNames.Unknown) : null,
            req.Version,
            etag = RequirementCommandService.Etag(req.Id, req.Version),
            webUrl = $"{origin}/tasks/{req.ProjectId:D}/requirements/{req.Id:D}",
            canWrite = role >= WorkspaceRole.ReadWrite,
            rollup.TaskCount,
            rollup.OpenTaskCount,
            rollup.DoneTaskCount,
            rollup.CanceledTaskCount,
            rollup.OverdueTaskCount,
            rollup.EstimatedPoints,
            rollup.SpentPoints,
            rollup.RemainingPoints,
            rollup.CompletionPercent,
            documentReferences = docRefs,
            attachments = attachmentViews,
            attachmentCount = attachmentViews.Length,
            tasks = childTasks
        };
    }

    private async Task<ILookup<Guid, OwnerView>> LoadOwnersAsync(Guid[] requirementIds, CancellationToken ct)
    {
        var owners = await (from membership in db.RequirementOwners.AsNoTracking()
                            join person in db.Owners.WithDisplayNames() on membership.UserId equals person.Id
                            where requirementIds.Contains(membership.RequirementId)
                            orderby membership.UserId
                            select new { membership.RequirementId, Owner = new OwnerView(person.Id, person.DisplayName) })
            .ToListAsync(ct);
        return owners.ToLookup(row => row.RequirementId, row => row.Owner);
    }

    private async Task<Dictionary<Guid, RequirementRollup>> ComputeRollupsAsync(
        Guid[] reqIds, DateOnly today, CancellationToken ct)
    {
        if (reqIds.Length == 0)
            return [];

        var stats = await db.ProjectTasks.AsNoTracking()
            .Where(t => t.RequirementId != null && reqIds.Contains(t.RequirementId.Value))
            .GroupBy(t => t.RequirementId!.Value)
            .Select(g => new
            {
                RequirementId = g.Key,
                TaskCount = g.Count(),
                OpenTaskCount = g.Count(t => t.StatusCategory == "todo" || t.StatusCategory == "in_progress"),
                DoneTaskCount = g.Count(t => t.StatusCategory == "done"),
                CanceledTaskCount = g.Count(t => t.StatusCategory == "canceled"),
                OverdueTaskCount = g.Count(t => (t.StatusCategory == "todo" || t.StatusCategory == "in_progress") && t.DueDate < today),
                EstimatedPoints = g.Sum(t => t.EstimatedPoints ?? 0m),
                SpentPoints = g.Sum(t => t.SpentPoints),
                RemainingPoints = g.Sum(t => t.EstimatedPoints != null
                    ? (t.EstimatedPoints.Value > t.SpentPoints ? t.EstimatedPoints.Value - t.SpentPoints : 0m)
                    : 0m)
            })
            .ToListAsync(ct);

        var map = new Dictionary<Guid, RequirementRollup>(stats.Count);
        foreach (var s in stats)
        {
            var effectiveTotal = s.TaskCount - s.CanceledTaskCount;
            var pct = effectiveTotal > 0
                ? (int)Math.Round(s.DoneTaskCount * 100.0 / effectiveTotal, MidpointRounding.AwayFromZero)
                : 0;
            map[s.RequirementId] = new RequirementRollup(
                s.TaskCount,
                s.OpenTaskCount,
                s.DoneTaskCount,
                s.CanceledTaskCount,
                s.OverdueTaskCount,
                TaskValidation.NormalizePoints(s.EstimatedPoints),
                TaskValidation.NormalizePoints(s.SpentPoints),
                TaskValidation.NormalizePoints(s.RemainingPoints),
                pct);
        }
        return map;
    }

    private async Task<object[]> ProjectDocRefsAsync(
        List<RequirementReference> refs, Guid actor, string origin, CancellationToken ct)
    {
        if (refs.Count == 0) return [];
        var documents = await references.ResolveDocumentsAsync(refs.Select(row => (row.WorkspaceId, row.NodeId)), actor, ct);
        return refs.Select(row =>
        {
            var document = documents[(row.WorkspaceId, row.NodeId)];
            return document.CanRead && document.Name is not null
                ? (object)new { referenceId = row.Id, row.WorkspaceId, row.NodeId, accessible = true, name = document.Name,
                    webUrl = $"{origin}/knowledge/{row.WorkspaceId:D}/file/{row.NodeId:D}" }
                : new { referenceId = row.Id, accessible = false, reason = "unavailable", label = "关联文档不可用" };
        }).ToArray();
    }

    private static string[] DeserializeTags(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<string[]>(json, JsonSerializerOptions.Web) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static readonly RequirementRollup EmptyRollup = new(0, 0, 0, 0, 0, 0m, 0m, 0m, 0);
}
