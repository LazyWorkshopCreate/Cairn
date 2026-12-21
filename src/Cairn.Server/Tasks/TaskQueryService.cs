using System.Data;
using System.Globalization;
using System.Text.Json;
using Cairn.Server.Tasks;
using Cairn.Server.Data;
using Cairn.Server.Identity;
using Cairn.Server.Projects;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Tasks;

public sealed record TaskListOptions(string? Status = null, string? Q = null, Guid? AssigneeId = null,
    bool MineOnly = false, bool IncludeDescendants = true, bool Overdue = false, bool NeedsReassignment = false,
    string? Cursor = null, int? Limit = null, string? Presentation = null, string? From = null,
    string? To = null, string? BucketStatus = null,
    string? Tags = null, int? Page = null, int? PageSize = null, string? GroupBy = null,
    Guid? RequirementId = null, bool Ungrouped = false);

public sealed class TaskSummary
{
    public Guid TaskId { get; init; }
    public Guid ProjectId { get; init; }
    public required string ProjectName { get; init; }
    public Guid? RequirementId { get; init; }
    public string? RequirementTitle { get; set; }
    public required string Title { get; init; }
    public Guid? AssigneeId { get; init; }
    public required string AssigneeDisplayName { get; init; }
    public DateOnly? DueDate { get; init; }
    public DateOnly? PlannedStartDate { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public DateOnly? ScheduleStart { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public DateOnly? ScheduleEnd { get; init; }
    public required string Status { get; init; }
    public string StatusName { get; set; } = string.Empty;
    public required string StatusCategory { get; init; }
    public string StatusColor { get; set; } = "gray";
    public bool IsOverdue { get; init; }
    public bool NeedsReassignment { get; set; }
    public string? LatestProgress { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    public long Version { get; init; }
    public string[] Tags { get; set; } = [];
    public int AttachmentCount { get; set; }
    public decimal? EstimatedPoints { get; set; }
    public decimal SpentPoints { get; set; }
    public decimal? RemainingPoints => EstimatedPoints is decimal est
        ? TaskValidation.NormalizePoints(Math.Max(0m, est - SpentPoints))
        : null;
    public string Etag => TaskCommandService.Etag(TaskId, Version);
    [System.Text.Json.Serialization.JsonIgnore] public string UrlOrigin { get; init; } = "";
    public string WebUrl => $"{UrlOrigin}/tasks/{ProjectId:D}/{TaskId:D}";
}

public sealed record GanttAssigneeGroup(
    Guid? AssigneeId,
    string AssigneeDisplayName,
    int TaskCount,
    int OverdueCount,
    int NeedsReassignmentCount,
    DateOnly SpanStart,
    DateOnly SpanEnd,
    int OverlapDays,
    bool ItemsTruncated,
    IReadOnlyList<TaskSummary> Items,
    decimal EstimatedPoints = 0m,
    decimal SpentPoints = 0m);

public sealed class TaskQueryService(CairnDbContext db, ProjectAccessService access, TaskCursor cursors,
    TaskReferenceResolver references, ShanghaiBusinessClock clock, CanonicalUrlBuilder? urls = null,
    ProjectWorkflowResolver? workflows = null)
{
    private ProjectWorkflowResolver Workflows => workflows ?? new ProjectWorkflowResolver(db);
    internal int MaxGanttItemsPerAssignee { get; set; } = 200;

    public static Guid? ParseScope(string scope) => scope == "all" ? null :
        Guid.TryParseExact(scope, "D", out var id) ? id : throw new TrackingException(400, "invalid_scope", "scope");

    public async Task<object> ListAsync(string scope, Guid actor, TaskListOptions options, CancellationToken ct)
    {
        var project = ParseScope(scope);
        var status = options.Status ?? "open";
        if (status is not ("open" or "all") && !ProjectWorkflowValidator.IsValidStatusKey(status))
            throw new TrackingException(400, "invalid_status", "status");
        var presentation = options.Presentation ?? "list";
        if (presentation is not ("list" or "gantt" or "status"))
            throw new TrackingException(400, "invalid_presentation", "presentation");
        if (presentation != "gantt" && (options.From != null || options.To != null))
            throw new TrackingException(400, "invalid_layout", options.From != null ? "from" : "to");

        if (options.GroupBy != null)
        {
            if (options.GroupBy is not ("task" or "assignee"))
                throw new TrackingException(400, "validation_error", "groupBy");
            if (presentation != "gantt")
                throw new TrackingException(400, "invalid_layout", "groupBy");
        }
        var groupBy = presentation == "gantt" ? (options.GroupBy ?? "task") : "task";

        if (options.Page != null || options.PageSize != null)
        {
            if (presentation != "list")
                throw new TrackingException(400, "invalid_layout", options.Page != null ? "page" : "pageSize");
            if (options.Page is null)
                throw new TrackingException(400, "invalid_layout", "pageSize");
            if (options.Cursor != null)
                throw new TrackingException(400, "invalid_layout", "cursor");
            if (options.Limit != null)
                throw new TrackingException(400, "invalid_layout", "limit");
            if (options.Page.Value < 1)
                throw new TrackingException(400, "validation_error", "page");
            if (options.PageSize is < 1 or > 100)
                throw new TrackingException(400, "validation_error", "pageSize");
        }

        if ((options.BucketStatus != null && (presentation != "status" || options.Cursor == null))
            || (presentation == "status" && options.Cursor != null && options.BucketStatus == null))
            throw new TrackingException(400, "invalid_layout", "bucketStatus");

        var tagKeys = TaskValidation.ParseTagFilters(options.Tags);
        var limit = presentation == "status"
            ? PageSize(options.Limit, 10, 50)
            : presentation == "gantt" && groupBy == "assignee"
                ? PageSize(options.Limit, 20, 50)
                : PageSize(options.Limit);
        var today = clock.Today;

        await using var read = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var visibleProjects = await VisibleProjectsAsync(project, actor, options.IncludeDescendants, ct);
        var query = Summaries(visibleProjects, today, includeLatestProgress: presentation != "gantt");
        if (status == "open") query = query.Where(t => t.StatusCategory == "todo" || t.StatusCategory == "in_progress");
        else if (status != "all") query = query.Where(t => t.Status == status);
        if (options.MineOnly)
        {
            var writable = access.ProjectsFor(actor, WorkspaceRole.ReadWrite).Select(p => p.Id);
            query = query.Where(t => t.AssigneeId == actor && writable.Contains(t.ProjectId));
        }
        if (options.Overdue) query = query.Where(t => t.IsOverdue);
        if (options.AssigneeId is Guid assignee) query = query.Where(t => t.AssigneeId == assignee);
        if (options.NeedsReassignment)
        {
            var writers = access.HumanWriterGrants();
            query = query.Where(t => (t.StatusCategory == "todo" || t.StatusCategory == "in_progress")
                && t.AssigneeId != null
                && !writers.Any(w => w.ProjectId == t.ProjectId && w.UserId == t.AssigneeId));
        }
        if (options.RequirementId is Guid reqFilter && options.Ungrouped)
            throw new TrackingException(400, "validation_error", "requirementId");
        if (options.RequirementId is Guid reqIdFilter)
            query = query.Where(t => t.RequirementId == reqIdFilter);
        if (options.Ungrouped)
            query = query.Where(t => t.RequirementId == null);
        var keyword = SearchText(options.Q);
        if (!string.IsNullOrEmpty(keyword))
        {
            var pattern = TrackingSearch.ContainsPattern(keyword);
            query = query.Where(t => EF.Functions.ILike(t.Title, pattern, "\\"));
        }
        foreach (var tagKey in tagKeys)
        {
            var key = tagKey;
            query = query.Where(t => db.TaskTags.Any(tt => tt.TaskId == t.TaskId && tt.TagKey == key));
        }

        var context = TrackingWrite.IntentHash(presentation, actor,
            new
            {
                project,
                options.IncludeDescendants,
                options.MineOnly,
                options.AssigneeId,
                options.Overdue,
                options.NeedsReassignment,
                options.RequirementId,
                options.Ungrouped,
                status,
                keyword,
                tags = tagKeys,
                groupBy
            });
        var dateBinding = options.Overdue ? today : (DateOnly?)null;
        var cursor = cursors.Decode(options.Cursor, context, dateBinding);
        if (cursor != null)
        {
            if (presentation == "gantt" && groupBy == "assignee")
            {
                if (cursor.Name is null || cursor.BucketStatus != null)
                    throw new TrackingException(400, "invalid_cursor", "cursor");
            }
            else if (cursor.BucketStatus != options.BucketStatus || cursor.Name != null)
            {
                throw new TrackingException(400, "invalid_cursor", "cursor");
            }
        }

        var canCreateTask = await access.ProjectsFor(actor, WorkspaceRole.ReadWrite)
            .AnyAsync(p => project == null || p.Id == project, ct);
        var nextBusinessDayAt = ShanghaiBusinessClock.NextBusinessDayAt(today);
        var position = new TaskPagePosition(context, Guid.Empty, BusinessDate: dateBinding);
        object result;

        if (presentation == "status")
        {
            var (bucketMode, bucketDefs) = await ResolveStatusBucketsAsync(visibleProjects, status, ct);
            var validBucketKeys = bucketDefs.Select(b => b.Key).ToArray();
            if (options.BucketStatus != null && !validBucketKeys.Contains(options.BucketStatus, StringComparer.Ordinal))
                throw new TrackingException(400, "invalid_layout", "bucketStatus");

            var requestedDefs = options.BucketStatus is null
                ? bucketDefs
                : bucketDefs.Where(b => b.Key == options.BucketStatus).ToArray();
            var requestedKeys = requestedDefs.Select(b => b.Key).ToArray();

            var counts = bucketMode == "category"
                ? await query.Where(t => requestedKeys.Contains(t.StatusCategory)).GroupBy(t => t.StatusCategory)
                    .Select(group => new { Status = group.Key, Count = group.Count() })
                    .ToDictionaryAsync(group => group.Status, group => group.Count, ct)
                : await query.Where(t => requestedKeys.Contains(t.Status)).GroupBy(t => t.Status)
                    .Select(group => new { Status = group.Key, Count = group.Count() })
                    .ToDictionaryAsync(group => group.Status, group => group.Count, ct);

            var buckets = new List<TaskBucket>();
            var allItems = new List<TaskSummary>();
            foreach (var def in requestedDefs)
            {
                var bucketQuery = bucketMode == "category"
                    ? query.Where(t => t.StatusCategory == def.Key)
                    : query.Where(t => t.Status == def.Key);
                var page = await PageAsync(bucketQuery, cursor,
                    position with { BucketStatus = def.Key }, limit, ct);
                allItems.AddRange(page.Items);
                buckets.Add(new(def.Key, def.Name, def.Category, def.Color,
                    counts.GetValueOrDefault(def.Key), page.Items, page.NextCursor));
            }
            await EnrichSummariesAsync(allItems, ct);
            result = new { presentation, bucketMode, buckets, businessDate = today, nextBusinessDayAt, canCreateTask };
        }
        else if (presentation == "gantt")
        {
            var (from, to) = GanttWindow(options.From, options.To, today, cursor);
            var overlap = query.Where(t => t.ScheduleEnd >= from && t.ScheduleStart <= to);
            var totalCount = await overlap.CountAsync(ct);
            if (groupBy == "assignee")
            {
                var (assigneeCount, groups, nextCursor) = await GanttByAssigneeAsync(
                    overlap, from, to, cursor, position with { WindowFrom = from, WindowTo = to }, limit, ct);
                result = new
                {
                    presentation,
                    groupBy,
                    from,
                    to,
                    totalCount,
                    assigneeCount,
                    groups,
                    nextCursor,
                    businessDate = today,
                    nextBusinessDayAt,
                    canCreateTask
                };
            }
            else
            {
                var page = await PageAsync(overlap, cursor, position with { WindowFrom = from, WindowTo = to }, limit, ct);
                await EnrichSummariesAsync(page.Items, ct);
                result = new
                {
                    presentation,
                    groupBy,
                    from,
                    to,
                    totalCount,
                    page.Items,
                    page.NextCursor,
                    businessDate = today,
                    nextBusinessDayAt,
                    canCreateTask
                };
            }
        }
        else if (options.Page is int requestedPage)
        {
            var effectivePageSize = options.PageSize ?? 20;
            var totalCount = await query.CountAsync(ct);
            var totalPages = totalCount == 0 ? 1 : (int)Math.Ceiling((double)totalCount / effectivePageSize);
            var effectivePage = Math.Clamp(requestedPage, 1, totalPages);
            var items = totalCount == 0
                ? []
                : await OrderByDueDate(query)
                    .Skip((effectivePage - 1) * effectivePageSize)
                    .Take(effectivePageSize)
                    .ToListAsync(ct);
            await EnrichSummariesAsync(items, ct);
            result = new
            {
                presentation,
                items,
                totalCount,
                page = effectivePage,
                pageSize = effectivePageSize,
                totalPages,
                businessDate = today,
                nextBusinessDayAt,
                canCreateTask
            };
        }
        else
        {
            var page = await PageAsync(query, cursor, position, limit, ct);
            await EnrichSummariesAsync(page.Items, ct);
            result = new { presentation, page.Items, page.NextCursor, businessDate = today, nextBusinessDayAt, canCreateTask };
        }

        await read.CommitAsync(ct);
        return result;
    }

    private async Task<(int AssigneeCount, List<GanttAssigneeGroup> Groups, string? NextCursor)> GanttByAssigneeAsync(
        IQueryable<TaskSummary> overlap, DateOnly from, DateOnly to,
        TaskPagePosition? cursor, TaskPagePosition position, int limit, CancellationToken ct)
    {
        var assigneeCount = await overlap.Select(t => t.AssigneeId ?? Guid.Empty).Distinct().CountAsync(ct);
        if (assigneeCount == 0)
            return (0, [], null);

        var assigneesQuery = overlap
            .GroupBy(t => new { Key = t.AssigneeId ?? Guid.Empty, t.AssigneeDisplayName })
            .Select(g => new
            {
                g.Key.Key,
                g.Key.AssigneeDisplayName,
                TaskCount = g.Count(),
                OverdueCount = g.Count(t => t.IsOverdue),
                SpanStart = g.Min(t => t.ScheduleStart),
                SpanEnd = g.Max(t => t.ScheduleEnd),
                EstimatedPoints = g.Sum(t => t.EstimatedPoints ?? 0m),
                SpentPoints = g.Sum(t => t.SpentPoints)
            });

        if (cursor != null)
        {
            assigneesQuery = assigneesQuery.Where(a =>
                string.Compare(a.AssigneeDisplayName, cursor.Name) > 0
                || (a.AssigneeDisplayName == cursor.Name && a.Key.CompareTo(cursor.Id) > 0));
        }

        var page = await assigneesQuery
            .OrderBy(a => a.AssigneeDisplayName).ThenBy(a => a.Key)
            .Take(limit + 1)
            .ToListAsync(ct);

        string? nextCursor = null;
        if (page.Count > limit)
        {
            page.RemoveAt(limit);
            var last = page[^1];
            nextCursor = cursors.Encode(position with { Id = last.Key, Name = last.AssigneeDisplayName });
        }

        if (page.Count == 0)
            return (assigneeCount, [], null);

        var pageAssigneeIds = page.Select(a => a.Key).ToArray();
        var clamped = overlap.Where(t => pageAssigneeIds.Contains(t.AssigneeId ?? Guid.Empty)
            && t.ScheduleStart != null && t.ScheduleEnd != null && t.ScheduleStart <= t.ScheduleEnd);
        var startDeltas = clamped
            .GroupBy(t => new { Key = t.AssigneeId ?? Guid.Empty, Day = t.ScheduleStart!.Value < from ? from : t.ScheduleStart.Value })
            .Select(g => new { g.Key.Key, g.Key.Day, Delta = g.Count(), IsEnd = false });
        var endDeltas = clamped
            .GroupBy(t => new { Key = t.AssigneeId ?? Guid.Empty, Day = t.ScheduleEnd!.Value > to ? to : t.ScheduleEnd.Value })
            .Select(g => new { g.Key.Key, g.Key.Day, Delta = -g.Count(), IsEnd = true });
        var deltas = await startDeltas.Concat(endDeltas).ToListAsync(ct);
        var overlapDaysByAssignee = ComputeOverlapDaysFromDeltas(
            deltas.Select(d => (d.Key, d.Day, d.Delta, d.IsEnd)), from, to);

        var assignedPageIds = page.Where(a => a.Key != Guid.Empty).Select(a => a.Key).ToArray();
        var needsReassignmentByAssignee = new Dictionary<Guid, int>();
        HashSet<(Guid ProjectId, Guid UserId)>? knownValidWriters = null;
        if (assignedPageIds.Length > 0)
        {
            var openPairs = await overlap
                .Where(t => (t.StatusCategory == "todo" || t.StatusCategory == "in_progress")
                    && t.AssigneeId != null && assignedPageIds.Contains(t.AssigneeId.Value))
                .GroupBy(t => new { AssigneeId = t.AssigneeId!.Value, t.ProjectId })
                .Select(g => new { g.Key.AssigneeId, g.Key.ProjectId, Count = g.Count() })
                .ToListAsync(ct);
            if (openPairs.Count > 0)
            {
                var pairProjectIds = openPairs.Select(x => x.ProjectId).Distinct().ToArray();
                var pairUserIds = openPairs.Select(x => x.AssigneeId).Distinct().ToArray();
                knownValidWriters = await LoadHumanWritersAsync(pairProjectIds, pairUserIds, ct);
                foreach (var pair in openPairs)
                {
                    if (!knownValidWriters.Contains((pair.ProjectId, pair.AssigneeId)))
                        needsReassignmentByAssignee[pair.AssigneeId] = needsReassignmentByAssignee.GetValueOrDefault(pair.AssigneeId) + pair.Count;
                }
            }
        }

        var maxItems = MaxGanttItemsPerAssignee;
        var assigneeKeys = overlap
            .Where(t => pageAssigneeIds.Contains(t.AssigneeId ?? Guid.Empty))
            .Select(t => new { Key = t.AssigneeId ?? Guid.Empty })
            .Distinct();
        var allItems = await assigneeKeys
            .SelectMany(a => overlap
                .Where(t => (t.AssigneeId ?? Guid.Empty) == a.Key)
                .OrderBy(t => t.ScheduleStart)
                .ThenBy(t => t.DueDate)
                .ThenBy(t => t.TaskId)
                .Take(maxItems))
            .ToListAsync(ct);
        var itemsByAssignee = allItems
            .GroupBy(t => t.AssigneeId ?? Guid.Empty)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(t => t.ScheduleStart ?? t.DueDate)
                    .ThenBy(t => t.DueDate is null)
                    .ThenBy(t => t.DueDate)
                    .ThenBy(t => t.TaskId)
                    .ToList());

        await EnrichSummariesAsync(allItems, ct, knownValidWriters);

        var groups = page.Select(a =>
        {
            var items = itemsByAssignee.GetValueOrDefault(a.Key) ?? [];
            return new GanttAssigneeGroup(
                a.Key == Guid.Empty ? null : a.Key,
                a.AssigneeDisplayName,
                a.TaskCount,
                a.OverdueCount,
                needsReassignmentByAssignee.GetValueOrDefault(a.Key),
                a.SpanStart!.Value,
                a.SpanEnd!.Value,
                overlapDaysByAssignee.GetValueOrDefault(a.Key),
                a.TaskCount > items.Count,
                items,
                TaskValidation.NormalizePoints(a.EstimatedPoints),
                TaskValidation.NormalizePoints(a.SpentPoints));
        }).ToList();

        return (assigneeCount, groups, nextCursor);
    }

    private static Dictionary<Guid, int> ComputeOverlapDaysFromDeltas(
        IEnumerable<(Guid Key, DateOnly Day, int Delta, bool IsEnd)> deltas, DateOnly from, DateOnly to)
    {
        var days = to.DayNumber - from.DayNumber + 1;
        var diffs = new Dictionary<Guid, int[]>();
        foreach (var (key, day, delta, isEnd) in deltas)
        {
            var index = day.DayNumber - from.DayNumber + (isEnd ? 1 : 0);
            if (index < 0 || index > days) continue;
            if (!diffs.TryGetValue(key, out var diff))
            {
                diff = new int[days + 1];
                diffs[key] = diff;
            }
            diff[index] += delta;
        }
        var result = new Dictionary<Guid, int>(diffs.Count);
        foreach (var (key, diff) in diffs)
        {
            var active = 0;
            var overlapDays = 0;
            for (var i = 0; i < days; i++)
            {
                active += diff[i];
                if (active >= 2) overlapDays++;
            }
            result[key] = overlapDays;
        }
        return result;
    }

    private async Task<HashSet<(Guid ProjectId, Guid UserId)>> LoadHumanWritersAsync(
        Guid[] projectIds, Guid[] userIds, CancellationToken ct)
    {
        if (projectIds.Length == 0 || userIds.Length == 0)
            return [];
        var rows = await access.HumanWriterGrants()
            .Where(w => projectIds.Contains(w.ProjectId) && userIds.Contains(w.UserId))
            .Select(w => new { w.ProjectId, w.UserId })
            .Distinct()
            .ToListAsync(ct);
        return rows.Select(w => (w.ProjectId, w.UserId)).ToHashSet();
    }

    private async Task PopulateNeedsReassignmentAsync(
        List<TaskSummary> items, CancellationToken ct,
        HashSet<(Guid ProjectId, Guid UserId)>? knownValidWriters = null)
    {
        var candidates = items
            .Where(t => (t.StatusCategory == "todo" || t.StatusCategory == "in_progress") && t.AssigneeId is not null)
            .ToArray();
        if (candidates.Length == 0) return;
        var validWriters = knownValidWriters ?? await LoadHumanWritersAsync(
            candidates.Select(t => t.ProjectId).Distinct().ToArray(),
            candidates.Select(t => t.AssigneeId!.Value).Distinct().ToArray(),
            ct);
        foreach (var item in candidates)
            item.NeedsReassignment = !validWriters.Contains((item.ProjectId, item.AssigneeId!.Value));
    }

    private async Task EnrichSummariesAsync(
        List<TaskSummary> items, CancellationToken ct,
        HashSet<(Guid ProjectId, Guid UserId)>? knownValidWriters = null)
    {
        if (items.Count == 0) return;
        await PopulateNeedsReassignmentAsync(items, ct, knownValidWriters);
        var taskIds = items.Select(t => t.TaskId).Distinct().ToArray();
        var projectIds = items.Select(t => t.ProjectId).Distinct().ToArray();
        var workflowMap = await Workflows.ResolveBatchAsync(projectIds, ct);
        var tags = await db.TaskTags.AsNoTracking()
            .Where(t => taskIds.Contains(t.TaskId))
            .OrderBy(t => t.SortOrder).ThenBy(t => t.TagKey)
            .Select(t => new { t.TaskId, t.Tag })
            .ToListAsync(ct);
        var tagLookup = tags.ToLookup(t => t.TaskId, t => t.Tag);
        var attachmentCounts = await db.TaskAttachments.AsNoTracking()
            .Where(a => a.TaskId != null && taskIds.Contains(a.TaskId.Value)
                && a.ScopeKind == "task" && a.RemovedVersion == null)
            .GroupBy(a => a.TaskId!.Value)
            .Select(g => new { TaskId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.TaskId, x => x.Count, ct);
        foreach (var item in items)
        {
            item.Tags = tagLookup[item.TaskId].ToArray();
            item.AttachmentCount = attachmentCounts.GetValueOrDefault(item.TaskId);
            var state = workflowMap.TryGetValue(item.ProjectId, out var wf)
                ? wf.Definition.FindState(item.Status)
                : null;
            item.StatusName = state?.Name ?? DefaultStatusLabel(item.Status);
            item.StatusColor = state?.Color ?? DefaultStatusColor(item.StatusCategory);
            item.EstimatedPoints = item.EstimatedPoints is decimal est ? TaskValidation.NormalizePoints(est) : null;
            item.SpentPoints = TaskValidation.NormalizePoints(item.SpentPoints);
        }
        var reqIds = items.Where(i => i.RequirementId.HasValue).Select(i => i.RequirementId!.Value).Distinct().ToArray();
        if (reqIds.Length > 0)
        {
            var reqTitles = await db.ProjectRequirements.AsNoTracking()
                .Where(r => reqIds.Contains(r.Id))
                .ToDictionaryAsync(r => r.Id, r => r.Title, ct);
            foreach (var item in items)
            {
                if (item.RequirementId is Guid rid && reqTitles.TryGetValue(rid, out var rTitle))
                    item.RequirementTitle = rTitle;
            }
        }
    }

    public async Task<IReadOnlyList<TaskSummary>> ListForRequirementAsync(Guid projectId, Guid requirementId, Guid actor, CancellationToken ct)
    {
        var today = clock.Today;
        if (db.Database.CurrentTransaction is not null)
        {
            var visible = await VisibleProjectsAsync(projectId, actor, descendants: false, ct);
            return await ListForRequirementCoreAsync(visible, requirementId, today, ct);
        }
        await using var read = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var visibleProjects = await VisibleProjectsAsync(projectId, actor, descendants: false, ct);
        var items = await ListForRequirementCoreAsync(visibleProjects, requirementId, today, ct);
        await read.CommitAsync(ct);
        return items;
    }

    internal Task<IReadOnlyList<TaskSummary>> ListForAuthorizedRequirementInTransactionAsync(
        Guid projectId, Guid requirementId, DateOnly today, CancellationToken ct)
    {
        var visible = db.Projects.AsNoTracking().Where(p => p.Id == projectId).Select(p => p.Id);
        return ListForRequirementCoreAsync(visible, requirementId, today, ct);
    }

    private async Task<IReadOnlyList<TaskSummary>> ListForRequirementCoreAsync(
        IQueryable<Guid> visible, Guid requirementId, DateOnly today, CancellationToken ct)
    {
        var items = await Summaries(visible, today)
            .Where(t => t.RequirementId == requirementId)
            .OrderBy(t => t.StatusCategory == "done" || t.StatusCategory == "canceled" ? 1 : 0)
            .ThenBy(t => t.DueDate)
            .ThenBy(t => t.TaskId)
            .ToListAsync(ct);
        await EnrichSummariesAsync(items, ct);
        return items;
    }

    public async Task<object> TagsAsync(string scope, Guid actor, bool includeDescendants, string? q, int? limit, CancellationToken ct)
    {
        var project = ParseScope(scope);
        var pageSize = PageSize(limit, defaultSize: 30, maximum: 100);
        var keyword = SearchText(q);
        await using var read = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var visible = await VisibleProjectsAsync(project, actor, includeDescendants, ct);
        var query = db.TaskTags.AsNoTracking().Where(t => visible.Contains(t.ProjectId));
        if (!string.IsNullOrEmpty(keyword))
        {
            var cleaned = keyword.TrimStart('#').Trim();
            if (!string.IsNullOrEmpty(cleaned))
            {
                var pattern = TrackingSearch.ContainsPattern(cleaned);
                query = query.Where(t => EF.Functions.ILike(t.Tag, pattern, "\\"));
            }
        }
        var rows = await query
            .GroupBy(t => t.TagKey)
            .Select(g => new { TagKey = g.Key, Tag = g.Min(x => x.Tag)!, Count = g.Count() })
            .OrderByDescending(x => x.Count).ThenBy(x => x.TagKey)
            .Take(pageSize)
            .ToListAsync(ct);
        await read.CommitAsync(ct);
        return new { items = rows.Select(r => new { tag = r.Tag, count = r.Count }).ToArray() };
    }

    private sealed record TaskBucket(
        string Status,
        string StatusName,
        string StatusCategory,
        string StatusColor,
        int TotalCount,
        List<TaskSummary> Items,
        string? NextCursor);

    private async Task<(string BucketMode, WorkflowStateDefinition[] Buckets)> ResolveStatusBucketsAsync(
        IQueryable<Guid> visibleProjects, string statusFilter, CancellationToken ct)
    {
        var projectIds = await visibleProjects.ToArrayAsync(ct);
        var wfMap = await Workflows.ResolveBatchAsync(projectIds, ct);
        var distinctSignatures = wfMap.Values
            .Select(w => w.SourceProjectId?.ToString("D") ?? "platform_default")
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (statusFilter is not ("open" or "all"))
        {
            var matched = wfMap.Values.Select(w => w.Definition.FindState(statusFilter)).FirstOrDefault(s => s is not null);
            var single = matched ?? new WorkflowStateDefinition(statusFilter, DefaultStatusLabel(statusFilter),
                statusFilter is "todo" or "in_progress" or "done" or "canceled" ? statusFilter : "in_progress",
                DefaultStatusColor(statusFilter), 0);
            return ("workflow", [single]);
        }

        if (distinctSignatures.Length <= 1)
        {
            var def = wfMap.Values.FirstOrDefault()?.Definition ?? ProjectWorkflowPresets.DefaultFourState;
            var states = statusFilter == "open"
                ? def.States.Where(s => WorkflowDefinition.IsOpenCategory(s.Category)).ToArray()
                : def.States;
            return ("workflow", states);
        }

        var categoryBuckets = ProjectWorkflowPresets.DefaultFourState.States;
        return ("category", statusFilter == "open"
            ? categoryBuckets.Where(s => WorkflowDefinition.IsOpenCategory(s.Category)).ToArray()
            : categoryBuckets);
    }

    private static string DefaultStatusLabel(string key) => key switch
    {
        "todo" => "待办",
        "in_progress" => "进行中",
        "done" => "已完成",
        "canceled" => "已取消",
        _ => key
    };

    private static string DefaultStatusColor(string category) => category switch
    {
        "in_progress" => "blue",
        "done" => "green",
        _ => "gray"
    };

    private async Task<(List<TaskSummary> Items, string? NextCursor)> PageAsync(IQueryable<TaskSummary> query,
        TaskPagePosition? cursor, TaskPagePosition position, int limit, CancellationToken ct)
    {
        if (cursor is { DueDate: { } due })
            query = query.Where(t => t.DueDate == null || t.DueDate > due || t.DueDate == due && t.TaskId.CompareTo(cursor.Id) > 0);
        else if (cursor != null)
            query = query.Where(t => t.DueDate == null && t.TaskId.CompareTo(cursor.Id) > 0);
        var items = await OrderByDueDate(query).Take(limit + 1).ToListAsync(ct);
        if (items.Count <= limit) return (items, null);
        items.RemoveAt(limit);
        var last = items[^1];
        return (items, cursors.Encode(position with { Id = last.TaskId, DueDate = last.DueDate }));
    }

    private static IOrderedQueryable<TaskSummary> OrderByDueDate(IQueryable<TaskSummary> query) =>
        query.OrderBy(t => t.DueDate).ThenBy(t => t.TaskId);

    private static (DateOnly From, DateOnly To) GanttWindow(string? from, string? to, DateOnly today, TaskPagePosition? cursor)
    {
        if (from == null && to == null)
        {
            if (cursor is { WindowFrom: { } start, WindowTo: { } end }) return (start, end);
            if (cursor != null) throw new TrackingException(400, "invalid_cursor", "cursor");
            return (new DateOnly(today.Year, today.Month, 1),
                new DateOnly(today.Year, today.Month, DateTime.DaysInMonth(today.Year, today.Month)));
        }
        if (!DateOnly.TryParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var first))
            throw new TrackingException(400, "invalid_date", "from");
        if (!DateOnly.TryParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var last))
            throw new TrackingException(400, "invalid_date", "to");
        if (last < first || last.DayNumber - first.DayNumber >= 93)
            throw new TrackingException(400, "invalid_date_range", "to");
        if (cursor != null && (cursor.WindowFrom != first || cursor.WindowTo != last))
            throw new TrackingException(400, "invalid_cursor", "cursor");
        return (first, last);
    }

    private async Task<IQueryable<Guid>> VisibleProjectsAsync(Guid? projectId, Guid actor, bool descendants, CancellationToken ct)
    {
        var projects = access.ProjectsFor(actor);
        if (projectId is Guid id)
        {
            if (!await projects.AnyAsync(p => p.Id == id, ct)) throw new TrackingException(404, "not_found");
            projects = descendants
                ? projects.Where(p => db.ProjectClosures.Any(c => c.AncestorId == id && c.DescendantId == p.Id))
                : projects.Where(p => p.Id == id);
        }
        return projects.Select(p => p.Id);
    }

    private IQueryable<TaskSummary> Summaries(IQueryable<Guid> projects, DateOnly today, bool includeLatestProgress = true)
    {
        var origin = urls?.Origin ?? "";
        return from task in db.ProjectTasks.AsNoTracking()
               join project in db.Projects on task.ProjectId equals project.Id
               join person in db.Owners.WithDisplayNames() on task.AssigneeId equals person.Id into people
               from assignee in people.DefaultIfEmpty()
               where projects.Contains(project.Id)
               select new TaskSummary
               {
                   UrlOrigin = origin,
                   TaskId = task.Id,
                   ProjectId = project.Id,
                   ProjectName = project.Name,
                   RequirementId = task.RequirementId,
                   Title = task.Title,
                   AssigneeId = task.AssigneeId,
                   AssigneeDisplayName = assignee.DisplayName ?? UserDisplayNames.Unassigned,
                   DueDate = task.DueDate,
                   PlannedStartDate = task.PlannedStartDate,
                   ScheduleStart = task.ScheduleStart,
                   ScheduleEnd = task.ScheduleEnd,
                   Status = task.Status,
                   StatusCategory = task.StatusCategory,
                   EstimatedPoints = task.EstimatedPoints,
                   SpentPoints = task.SpentPoints,
                   CreatedAt = task.CreatedAt,
                   UpdatedAt = task.UpdatedAt,
                   Version = task.Version,
                   IsOverdue = (task.StatusCategory == "todo" || task.StatusCategory == "in_progress") && task.DueDate < today,
                   NeedsReassignment = false,
                   LatestProgress = includeLatestProgress
                       ? db.ProjectTaskEvents.Where(e => e.TaskId == task.Id && e.Version >= task.ReopenedVersion
                               && e.Note != null && (e.Kind == "progress" || e.Kind == "transitioned"))
                           .OrderByDescending(e => e.Version).Select(e => e.NotePlainSummary).FirstOrDefault()
                       : null
               };
    }

    public async Task<object> PeopleAsync(string scope, Guid actor, bool filter, bool includeDescendants, string? q,
        string? cursor, int? limit, CancellationToken ct)
    {
        var project = ParseScope(scope);
        var pageSize = PageSize(limit);
        var keyword = SearchText(q);
        await using var read = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var visible = await VisibleProjectsAsync(project, actor, includeDescendants, ct);
        IQueryable<Guid> candidateIds;
        if (filter) candidateIds = db.ProjectTasks.Where(t => t.AssigneeId != null && visible.Contains(t.ProjectId))
            .Select(t => t.AssigneeId!.Value);
        else
        {
            if (project is not Guid id) throw new TrackingException(422, "project_required", "projectId");
            if (await access.RoleAsync(id, actor, ct) < WorkspaceRole.ReadWrite) throw new TrackingException(403, "forbidden");
            candidateIds = access.HumanWritersIn(id);
        }
        var accounts = filter ? db.Owners : db.Owners;
        var people = accounts.WithDisplayNames().Where(u => candidateIds.Contains(u.Id));
        if (!string.IsNullOrEmpty(keyword))
        {
            var pattern = TrackingSearch.ContainsPattern(keyword);
            people = people.Where(u => EF.Functions.ILike(u.DisplayName, pattern, "\\"));
        }
        var context = TrackingWrite.IntentHash("assignees", actor, new { project, filter, includeDescendants, keyword });
        if (cursors.Decode(cursor, context) is { } after)
            people = people.Where(u => string.Compare(u.DisplayName, after.Name) > 0 ||
                (u.DisplayName == after.Name && u.Id.CompareTo(after.Id) > 0));
        var items = await people.OrderBy(u => u.DisplayName).ThenBy(u => u.Id)
            .Select(u => new { u.Id, u.DisplayName }).Take(pageSize + 1).ToListAsync(ct);
        string? nextCursor = null;
        if (items.Count > pageSize)
        {
            items.RemoveAt(pageSize);
            nextCursor = cursors.Encode(new(context, items[^1].Id, Name: items[^1].DisplayName));
        }
        await read.CommitAsync(ct);
        return new { items, nextCursor };
    }

    public async Task<(long Version, string Etag)> StateAsync(Guid projectId, Guid taskId, Guid actor, CancellationToken ct)
    {
        var visible = access.ProjectsFor(actor).Select(p => p.Id);
        var version = await db.ProjectTasks.Where(t => t.ProjectId == projectId && t.Id == taskId && visible.Contains(t.ProjectId))
            .Select(t => (long?)t.Version).SingleOrDefaultAsync(ct) ?? throw new TrackingException(404, "not_found");
        return (version, TaskCommandService.Etag(taskId, version));
    }

    public async Task<object> DetailAsync(Guid projectId, Guid taskId, Guid actor, CancellationToken ct)
    {
        await using var read = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var projects = access.ProjectsFor(actor).Where(p => p.Id == projectId).Select(p => p.Id);
        var row = await Summaries(projects, clock.Today).SingleOrDefaultAsync(t => t.TaskId == taskId, ct)
            ?? throw new TrackingException(404, "not_found");
        await PopulateNeedsReassignmentAsync([row], ct);
        var task = await db.ProjectTasks.AsNoTracking().SingleAsync(t => t.Id == taskId, ct);
        var tags = await db.TaskTags.AsNoTracking()
            .Where(t => t.TaskId == taskId)
            .OrderBy(t => t.SortOrder).ThenBy(t => t.TagKey)
            .Select(t => t.Tag)
            .ToArrayAsync(ct);
        var attachmentRows = await db.TaskAttachments.AsNoTracking()
            .Where(a => a.TaskId == taskId && a.ProjectId == projectId
                && a.ScopeKind == "task" && a.RemovedVersion == null)
            .OrderBy(a => a.AddedVersion).ThenBy(a => a.Id)
            .ToListAsync(ct);
        var taskAttachments = attachmentRows.Select(TaskAttachmentService.ToView).ToArray();
        var ids = await db.TaskReferences.Where(r => r.TaskId == taskId && r.RemovedVersion == null)
            .OrderBy(r => r.AddedVersion).ThenBy(r => r.Id).Select(r => r.Id).ToListAsync(ct);
        var views = await references.ProjectAsync(ids, actor, ct);
        var role = await access.RoleAsync(projectId, actor, ct);
        var canWrite = role >= WorkspaceRole.ReadWrite;
        var effectiveWorkflow = await Workflows.ResolveAsync(projectId, ct);
        var currentState = effectiveWorkflow.Definition.FindState(task.Status);
        var isAdmin = await db.IsOwnerAsync(actor, ct);
        var allowedTransitions = ProjectWorkflowResolver.ComputeAllowedTransitions(
            effectiveWorkflow, task.Status, actor, isAdmin, role, task.AssigneeId);
        var closed = WorkflowDefinition.IsClosedCategory(task.StatusCategory);
        string[] actions = !canWrite
            ? []
            : closed
                ? (allowedTransitions.Length > 0 ? ["reopen", "references"] : ["references"])
                : (allowedTransitions.Length > 0
                    ? ["edit", "progress", "transition", "references", "attachments"]
                    : ["edit", "progress", "references", "attachments"]);
        var estimatedPoints = task.EstimatedPoints is decimal estPts ? TaskValidation.NormalizePoints(estPts) : (decimal?)null;
        var spentPoints = TaskValidation.NormalizePoints(task.SpentPoints);
        var remainingPoints = estimatedPoints is decimal ep ? TaskValidation.NormalizePoints(Math.Max(0m, ep - spentPoints)) : (decimal?)null;
        var people = await DisplayNamesAsync(task.ClosedBy is Guid closer ? [task.CreatedBy, closer] : [task.CreatedBy], ct);
        string? requirementTitle = null;
        if (task.RequirementId is Guid reqId)
        {
            requirementTitle = await db.ProjectRequirements.AsNoTracking()
                .Where(r => r.Id == reqId && r.ProjectId == projectId)
                .Select(r => r.Title)
                .SingleOrDefaultAsync(ct);
        }
        await read.CommitAsync(ct);
        return new
        {
            row.ProjectId,
            row.ProjectName,
            row.TaskId,
            requirementId = task.RequirementId,
            requirementTitle,
            row.Title,
            row.AssigneeId,
            row.AssigneeDisplayName,
            row.PlannedStartDate,
            row.DueDate,
            estimatedPoints,
            spentPoints,
            remainingPoints,
            row.Status,
            statusName = currentState?.Name ?? DefaultStatusLabel(task.Status),
            statusCategory = task.StatusCategory,
            statusColor = currentState?.Color ?? DefaultStatusColor(task.StatusCategory),
            allowedTransitions,
            row.IsOverdue,
            row.NeedsReassignment,
            row.LatestProgress,
            row.UpdatedAt,
            row.Version,
            row.Etag,
            row.WebUrl,
            task.Description,
            task.DescriptionFormat,
            tags,
            attachmentCount = taskAttachments.Length,
            attachments = taskAttachments,
            task.CreatedBy,
            task.CreatedAt,
            createdByDisplayName = people.GetValueOrDefault(task.CreatedBy, UserDisplayNames.Unknown),
            task.ClosedAt,
            task.ClosedBy,
            closedByDisplayName = task.ClosedBy is Guid id ? people.GetValueOrDefault(id, UserDisplayNames.Unknown) : null,
            task.ClosedChannel,
            task.CancelReason,
            task.CancelReasonFormat,
            canWrite,
            availableActions = actions,
            references = ids.Select(id => views[id]).ToArray()
        };
    }

    public async Task<object> EventsAsync(Guid projectId, Guid taskId, Guid actor, long? beforeVersion, int? limit, CancellationToken ct)
    {
        var pageSize = PageSize(limit);
        if (beforeVersion is <= 0) throw new TrackingException(400, "validation_error", "beforeVersion");
        await using var read = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await StateAsync(projectId, taskId, actor, ct);
        var rows = await db.ProjectTaskEvents.AsNoTracking().Where(e => e.TaskId == taskId &&
                (!beforeVersion.HasValue || e.Version < beforeVersion)).OrderByDescending(e => e.Version)
            .Take(pageSize + 1).ToListAsync(ct);
        long? nextBeforeVersion = null;
        if (rows.Count > pageSize)
        {
            rows.RemoveAt(pageSize);
            nextBeforeVersion = rows[^1].Version;
        }
        var events = rows.Select(row => (row, changes: JsonSerializer.Deserialize<EventChanges>(row.Changes, JsonSerializerOptions.Web)!)).ToList();
        var referenceIds = events.SelectMany(e => e.changes.AddedReferenceIds.Concat(e.changes.RemovedReferenceIds)).Distinct().ToList();
        var views = await references.ProjectAsync(referenceIds, actor, ct);

        var attachmentIds = events.SelectMany(e => e.changes.AddedAttachmentIds
            .Concat(e.changes.RemovedAttachmentIds)
            .Concat(e.changes.EventAttachmentIds)).Distinct().ToArray();
        var attachmentViews = attachmentIds.Length == 0
            ? new Dictionary<Guid, TaskAttachmentView>()
            : (await db.TaskAttachments.AsNoTracking()
                .Where(a => attachmentIds.Contains(a.Id) && a.ProjectId == projectId)
                .ToListAsync(ct)).ToDictionary(a => a.Id, TaskAttachmentService.ToView);

        var people = await DisplayNamesAsync(events.SelectMany(e => Assignees(e.changes.Fields).Append(e.row.ActorId))
            .Distinct().ToArray(), ct);
        var items = events.Select(e => new
        {
            actorDisplayName = people.GetValueOrDefault(e.row.ActorId, UserDisplayNames.Unknown),
            people = Assignees(e.changes.Fields).Distinct().ToDictionary(id => id, id => people.GetValueOrDefault(id, UserDisplayNames.Unknown)),
            e.row.Version,
            e.row.Kind,
            e.row.ActorId,
            e.row.Channel,
            e.row.ClientId,
            e.row.At,
            e.row.Note,
            e.row.NoteFormat,
            pointsDelta = e.row.PointsDelta is decimal pd ? TaskValidation.NormalizePoints(pd) : (decimal?)null,
            eventAttachments = e.changes.EventAttachmentIds
                .Where(attachmentViews.ContainsKey).Select(id => attachmentViews[id]).ToArray(),
            changes = new
            {
                e.changes.Fields,
                addedReferences = e.changes.AddedReferenceIds.Select(id => views[id]).ToArray(),
                removedReferences = e.changes.RemovedReferenceIds.Select(id => views[id]).ToArray(),
                addedAttachments = e.changes.AddedAttachmentIds
                    .Where(attachmentViews.ContainsKey).Select(id => attachmentViews[id]).ToArray(),
                removedAttachments = e.changes.RemovedAttachmentIds
                    .Where(attachmentViews.ContainsKey).Select(id => attachmentViews[id]).ToArray()
            }
        }).ToList();
        await read.CommitAsync(ct);
        return new { items, nextBeforeVersion };
    }

    private Task<Dictionary<Guid, string>> DisplayNamesAsync(Guid[] ids, CancellationToken ct) =>
        db.Owners.WithDisplayNames().Where(u => ids.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);

    private static IEnumerable<Guid> Assignees(JsonElement fields)
    {
        if (fields.ValueKind != JsonValueKind.Object || !fields.TryGetProperty("assigneeId", out var change))
            yield break;
        foreach (var value in change.EnumerateObject())
            if (value.Value.ValueKind == JsonValueKind.String && value.Value.TryGetGuid(out var id))
                yield return id;
    }

    private sealed class EventChanges
    {
        // Seeded or externally produced events may carry no field changes at all. A default
        // JsonElement has ValueKind=Undefined and throws when serialized by the MCP response
        // writer; an explicit empty object keeps the projection well-formed.
        public JsonElement Fields { get; init; } = JsonSerializer.SerializeToElement(new { });
        public Guid[] AddedReferenceIds { get; init; } = [];
        public Guid[] RemovedReferenceIds { get; init; } = [];
        public Guid[] AddedAttachmentIds { get; init; } = [];
        public Guid[] RemovedAttachmentIds { get; init; } = [];
        public Guid[] EventAttachmentIds { get; init; } = [];
    }

    private static int PageSize(int? limit, int defaultSize = 30, int maximum = 100) => limit < 1 || limit > maximum
        ? throw new TrackingException(400, "validation_error", "limit") : limit ?? defaultSize;

    private static string? SearchText(string? value) => value?.Any(char.IsControl) == true
        ? throw new TrackingException(400, "validation_error", "q") : value?.Trim();
}
