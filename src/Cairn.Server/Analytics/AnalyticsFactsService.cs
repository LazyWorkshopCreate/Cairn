using System.Linq.Expressions;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cairn.Server.Data;
using Cairn.Server.Identity;
using Cairn.Server.Projects;
using Cairn.Server.Releases;
using Cairn.Server.Tasks;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Analytics;

public sealed record AnalyticsGroup(Dictionary<string, string> GroupKey, Dictionary<string, string> Labels,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] decimal? Value,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Numerator,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Denominator);

public sealed record AnalyticsAggregation(string[] Columns, IReadOnlyList<AnalyticsGroup> Groups, AnalyticsGroup Totals);
public sealed record AnalyticsDrillPage(IReadOnlyList<object> Items, Guid? NextId, long? NextVersion = null);

public sealed class AnalyticsFactsService(CairnDbContext db, ProjectAccessService access, CanonicalUrlBuilder? urls = null)
{
    public async Task<AnalyticsAggregation> AggregateAsync(AnalyticsSpec spec, IQueryable<Guid> visibleProjects,
        DateOnly businessDate, CancellationToken ct)
    {
        var projects = FilterProjects(visibleProjects, spec.Filters);
        var facts = FilteredFacts(spec, projects, businessDate);
        var groups = new List<AnalyticsGroup>();
        long count = 0, successes = 0;
        decimal sumTotal = 0m;

        if (spec.GroupBy.Length == 0)
        {
            var sum = await facts.GroupBy(_ => 1)
                .Select(g => new { Count = g.LongCount(), Successes = g.LongCount(f => f.Succeeded), Total = g.Sum(f => f.Amount) })
                .SingleOrDefaultAsync(ct);
            count = sum?.Count ?? 0;
            successes = sum?.Successes ?? 0;
            sumTotal = sum?.Total ?? 0m;
            groups.Add(Group(spec, [], count, successes, sumTotal));
        }
        else
        {
            var aggregates = await facts.GroupBy(BucketSelector(spec))
                .Select(g => new { Bucket = g.Key, Count = g.LongCount(), Successes = g.LongCount(f => f.Succeeded), Total = g.Sum(f => f.Amount) })
                .Take(501).ToListAsync(ct);
            GuardLimit(aggregates.Count);
            foreach (var aggregate in aggregates)
            {
                var key = spec.GroupBy.ToDictionary(d => d.Field, d => aggregate.Bucket.Value(d.Field));
                groups.Add(Group(spec, key, aggregate.Count, aggregate.Successes, aggregate.Total));
                count += aggregate.Count;
                successes += aggregate.Successes;
                sumTotal += aggregate.Total;
            }

            if (spec.GroupBy.Any(d => d.Grain != null) && await projects.AnyAsync(ct))
                await FillDatesAsync(groups, spec, projects, spec.ResolveRange(businessDate)!, ct);
            await LabelAsync(groups, projects, ct);
            groups.Sort((a, b) =>
            {
                foreach (var dim in spec.GroupBy)
                {
                    int comparison = string.CompareOrdinal(a.GroupKey[dim.Field], b.GroupKey[dim.Field]);
                    if (comparison != 0) return comparison;
                }
                return 0;
            });
        }

        string[] columns = [.. spec.GroupBy.Select(g => g.Field), "value", .. spec.IsRatio ? new[] { "numerator", "denominator" } : []];
        return new(columns, groups, Group(spec, [], count, successes, sumTotal));
    }

    public async Task<AnalyticsDrillPage> DrillAsync(AnalyticsSpec spec, IQueryable<Guid> visibleProjects,
        DateOnly businessDate, JsonElement groupKey, string? ratioPart, Guid? afterId, int limit, CancellationToken ct,
        long? afterVersion = null)
    {
        if (limit is < 1 or > 100) throw AnalyticsSpecValidator.Bad("limit");
        if (ratioPart is not (null or "numerator" or "denominator") || !spec.IsRatio && ratioPart != null)
            throw AnalyticsSpecValidator.Bad("ratioPart");
        AnalyticsSpecValidator.CheckObject(groupKey, "groupKey", spec.GroupBy.Select(d => d.Field).ToArray());
        var facts = FilteredFacts(spec, FilterProjects(visibleProjects, spec.Filters), businessDate);
        var keys = groupKey.EnumerateObject().ToArray();
        if (keys.Length != 0 && keys.Length != spec.GroupBy.Length) throw AnalyticsSpecValidator.Bad("groupKey");
        foreach (var key in keys)
        {
            var dim = spec.GroupBy.Single(g => g.Field == key.Name);
            if (AnalyticsSpecValidator.IsUnassignedDrillKey(dim.Field, key.Value))
            {
                facts = facts.Where(f => f.AssigneeId == null);
                continue;
            }
            string value = AnalyticsSpecValidator.Normalize(dim.Field, key.Value, week: dim.Grain == "week");
            facts = Filter(facts, dim.Field, [value], dim.Grain);
        }
        if (ratioPart == "numerator") facts = facts.Where(f => f.Succeeded);
        List<Fact> page;
        if (spec.Source == "taskPointLogs")
        {
            if (afterId is Guid lastId && afterVersion is long lastVer)
                facts = facts.Where(f => f.Id.CompareTo(lastId) > 0 || (f.Id == lastId && f.EventVersion > lastVer));
            page = await facts.OrderBy(f => f.Id).ThenBy(f => f.EventVersion).Take(limit + 1).ToListAsync(ct);
        }
        else
        {
            if (afterId is Guid last) facts = facts.Where(f => f.Id.CompareTo(last) > 0);
            page = await facts.OrderBy(f => f.Id).Take(limit + 1).ToListAsync(ct);
        }
        Guid? next = page.Count > limit ? page[limit - 1].Id : null;
        long? nextVersion = page.Count > limit && spec.Source == "taskPointLogs" ? page[limit - 1].EventVersion : null;
        var rows = page.Take(limit).ToArray();
        var projectIds = rows.Select(row => row.ProjectId).Distinct().ToArray();
        var projectNames = projectIds.Length == 0 ? [] : await db.Projects.Where(project => projectIds.Contains(project.Id))
            .ToDictionaryAsync(project => project.Id, project => project.Name, ct);
        var userIds = (spec.Source switch
        {
            "tasksCurrent" => rows.Select(row => row.AssigneeId).Distinct().ToArray(),
            "taskPointLogs" => rows.SelectMany(row => new[] { row.AssigneeId, row.ActorId }).Distinct().ToArray(),
            _ => []
        }).OfType<Guid>().ToArray();
        var userNames = userIds.Length == 0 ? [] : await db.Owners.WithDisplayNames()
            .Where(user => userIds.Contains(user.Id)).ToDictionaryAsync(user => user.Id, user => user.DisplayName, ct);
        var origin = urls?.Origin ?? "";
        string AssigneeName(Guid? id) => id is Guid assignee
            ? userNames.GetValueOrDefault(assignee, UserDisplayNames.Unknown) : UserDisplayNames.Unassigned;
        var items = rows.Select<Fact, object>(f => spec.Source switch
        {
            "tasksCurrent" => new { taskId = f.Id, f.ProjectId, projectName = projectNames[f.ProjectId],
                f.Title, f.AssigneeId, assigneeDisplayName = AssigneeName(f.AssigneeId),
                f.Status, f.DueDate,
                estimatedPoints = f.EstimatedPoints is decimal ep ? TaskValidation.NormalizePoints(ep) : (decimal?)null,
                spentPoints = TaskValidation.NormalizePoints(f.SpentPoints),
                webUrl = $"{origin}/tasks/{f.ProjectId:D}/{f.Id:D}" },
            "taskPointLogs" => new { taskId = f.Id, eventVersion = f.EventVersion, f.ProjectId, projectName = projectNames[f.ProjectId],
                f.Title, f.AssigneeId, assigneeDisplayName = AssigneeName(f.AssigneeId),
                f.ActorId, actorDisplayName = userNames.GetValueOrDefault(f.ActorId, UserDisplayNames.Unknown),
                f.Status, pointsDelta = TaskValidation.NormalizePoints(f.PointsDelta ?? 0m), recordedAt = f.Timestamp,
                noteSummary = f.NoteSummary, webUrl = $"{origin}/tasks/{f.ProjectId:D}/{f.Id:D}" },
            "softwareVersions" => new { releaseId = f.Id, f.ProjectId, projectName = projectNames[f.ProjectId], f.Component, f.Version, registeredAt = f.Timestamp,
                webUrl = origin + ReleaseFacts.WebUrl(f.ProjectId, f.Id) },
            _ => new { resultId = f.Id, f.ReleaseId, f.ProjectId, projectName = projectNames[f.ProjectId],
                f.Component, f.Version, f.Environment, f.Action, f.Outcome, occurredAt = f.Timestamp, webUrl = origin + ReleaseFacts.WebUrl(f.ProjectId, f.ReleaseId, f.Id) }
        }).ToArray();
        return new(items, next, nextVersion);
    }

    private static IQueryable<Guid> FilterProjects(IQueryable<Guid> visible, AnalyticsFilter[] filters)
    {
        foreach (var filter in filters.Where(f => f.Field == "projectId"))
        {
            var requested = filter.Values.Select(Guid.Parse).ToArray();
            visible = visible.Where(id => requested.Contains(id));
        }
        return visible;
    }

    private IQueryable<Fact> FilteredFacts(AnalyticsSpec spec, IQueryable<Guid> projects, DateOnly today)
    {
        IQueryable<Fact> query;
        switch (spec.Source)
        {
            case "tasksCurrent":
                var tasks = db.ProjectTasks.AsNoTracking().Where(t => projects.Contains(t.ProjectId));
                if (spec.Metric == "openTaskCount")
                    tasks = tasks.Where(t => t.StatusCategory == "todo" || t.StatusCategory == "in_progress");
                if (spec.Metric == "overdueTaskCount")
                    tasks = tasks.Where(t => (t.StatusCategory == "todo" || t.StatusCategory == "in_progress") && t.DueDate < today);
                else if (spec.Metric == "estimatedPoints")
                    tasks = tasks.Where(t => t.EstimatedPoints != null && t.EstimatedPoints > 0m);
                else if (spec.Metric == "spentPoints")
                    tasks = tasks.Where(t => t.SpentPoints > 0m);
                else if (spec.Metric == "remainingPoints")
                    tasks = tasks.Where(t => t.EstimatedPoints != null && t.EstimatedPoints > t.SpentPoints);

                query = spec.Metric switch
                {
                    "estimatedPoints" => tasks.Select(t => new Fact { Id = t.Id, ProjectId = t.ProjectId, AssigneeId = t.AssigneeId,
                        Status = t.Status, DueDate = t.DueDate, Title = t.Title, EstimatedPoints = t.EstimatedPoints, SpentPoints = t.SpentPoints,
                        Amount = t.EstimatedPoints ?? 0m, Succeeded = false }),
                    "spentPoints" => tasks.Select(t => new Fact { Id = t.Id, ProjectId = t.ProjectId, AssigneeId = t.AssigneeId,
                        Status = t.Status, DueDate = t.DueDate, Title = t.Title, EstimatedPoints = t.EstimatedPoints, SpentPoints = t.SpentPoints,
                        Amount = t.SpentPoints, Succeeded = false }),
                    "remainingPoints" => tasks.Select(t => new Fact { Id = t.Id, ProjectId = t.ProjectId, AssigneeId = t.AssigneeId,
                        Status = t.Status, DueDate = t.DueDate, Title = t.Title, EstimatedPoints = t.EstimatedPoints, SpentPoints = t.SpentPoints,
                        Amount = (t.EstimatedPoints ?? 0m) - t.SpentPoints, Succeeded = false }),
                    _ => tasks.Select(t => new Fact { Id = t.Id, ProjectId = t.ProjectId, AssigneeId = t.AssigneeId,
                        Status = t.Status, DueDate = t.DueDate, Title = t.Title, EstimatedPoints = t.EstimatedPoints, SpentPoints = t.SpentPoints,
                        Amount = 0m, Succeeded = false })
                };
                break;
            case "taskPointLogs":
                query = from e in db.ProjectTaskEvents.AsNoTracking()
                        join t in db.ProjectTasks.AsNoTracking() on e.TaskId equals t.Id
                        where e.PointsDelta != null && projects.Contains(e.ProjectId)
                        select new Fact
                        {
                            Id = e.TaskId,
                            EventVersion = e.Version,
                            ProjectId = e.ProjectId,
                            AssigneeId = t.AssigneeId,
                            ActorId = e.ActorId,
                            Status = t.Status,
                            Title = t.Title,
                            Timestamp = e.At,
                            Amount = e.PointsDelta!.Value,
                            PointsDelta = e.PointsDelta,
                            NoteSummary = e.NotePlainSummary,
                            Succeeded = false
                        };
                break;
            case "softwareVersions":
                query = db.SoftwareReleases.AsNoTracking().Where(r => r.VoidedAt == null && projects.Contains(r.ProjectId))
                    .Select(r => new Fact { Id = r.Id, ProjectId = r.ProjectId, Component = r.ComponentKey, Version = r.VersionKey,
                        Timestamp = r.RegisteredAt, Amount = 0m, Succeeded = false });
                break;
            default:
                var entries = ReleaseFacts.EffectiveResults(db).Where(e => projects.Contains(e.ProjectId));
                if (spec.IsRatio) entries = entries.Where(e => e.Action == "deploy");
                query = from e in entries join r in db.SoftwareReleases on e.ReleaseId equals r.Id
                        select new Fact { Id = e.Id, ProjectId = e.ProjectId, ReleaseId = e.ReleaseId,
                            Component = r.ComponentKey, Version = r.VersionKey, Environment = e.EnvironmentKey!,
                            Action = e.Action!, Outcome = e.Outcome!, Timestamp = e.OccurredAt!.Value, Amount = 0m, Succeeded = e.Outcome == "succeeded" };
                break;
        }
        if (spec.ResolveRange(today) is { } range)
        {
            DateOnly end = range.To.AddDays(1);
            if (spec.Source == "tasksCurrent")
                query = query.Where(f => f.DueDate >= range.From && f.DueDate < end);
            else
            {
                var startUtc = ShanghaiBusinessClock.NextBusinessDayAt(range.From.AddDays(-1));
                var endUtc = ShanghaiBusinessClock.NextBusinessDayAt(range.To);
                query = query.Where(f => f.Timestamp >= startUtc && f.Timestamp < endUtc);
            }
        }
        foreach (var filter in spec.Filters.Where(f => f.Field != "projectId"))
            query = Filter(query, filter.Field, filter.Values, null);
        return query;
    }

    private static IQueryable<Fact> Filter(IQueryable<Fact> facts, string field, string[] values, string? grain)
    {
        if (field is "assigneeId" or "projectId" or "actorId")
        {
            var includeUnassigned = field == "assigneeId" && values.Contains(AnalyticsSpecValidator.UnassignedKey);
            var ids = values.Where(value => value != AnalyticsSpecValidator.UnassignedKey).Select(Guid.Parse).ToArray();
            return field == "projectId"
                ? facts.Where(f => ids.Contains(f.ProjectId))
                : field == "assigneeId"
                    ? facts.Where(f => f.AssigneeId == null ? includeUnassigned : ids.Contains(f.AssigneeId.Value))
                    : facts.Where(f => ids.Contains(f.ActorId));
        }
        if (field is "dueDate" or "registeredAt" or "occurredAt" or "recordedAt")
        {
            var dates = values.Select(v => AnalyticsSpecValidator.Date(v, field, week: grain == "week")).ToArray();
            grain ??= "day";
            return field == "dueDate" ? facts.Where(f => dates.Contains(CairnDbContext.DateTruncDate(grain, f.DueDate)))
                : facts.Where(f => dates.Contains(CairnDbContext.DateTruncShanghai(grain, f.Timestamp)));
        }
        return field switch
        {
            "component" => facts.Where(f => values.Contains(f.Component)),
            "version" => facts.Where(f => values.Contains(f.Version)),
            "status" => facts.Where(f => values.Contains(f.Status)),
            "environment" => facts.Where(f => values.Contains(f.Environment)),
            "action" => facts.Where(f => values.Contains(f.Action)),
            "outcome" => facts.Where(f => values.Contains(f.Outcome)),
            _ => throw AnalyticsSpecValidator.Bad("filters")
        };
    }

    private static AnalyticsGroup Group(AnalyticsSpec spec, Dictionary<string, string> key, long count, long succeeded, decimal sumTotal)
    {
        var labels = new Dictionary<string, string>(key);
        foreach (var dimension in spec.GroupBy.Where(d => d.Grain == "week"))
        {
            if (key.TryGetValue(dimension.Field, out var monday))
                labels[dimension.Field] = $"{monday} ~ {AnalyticsSpecValidator.Iso(AnalyticsSpecValidator.Date(monday, dimension.Field, week: true).AddDays(6))}";
        }
        decimal? value = spec.IsRatio
            ? count == 0 ? null : (decimal)succeeded / count
            : spec.IsSum ? TaskValidation.NormalizePoints(sumTotal) : count;
        return new(key, labels, value, spec.IsRatio ? succeeded : null, spec.IsRatio ? count : null);
    }

    private static void GuardLimit(int count)
    {
        if (count > 500) throw new TrackingException(422, "too_many_groups", "groupBy");
    }

    private async Task FillDatesAsync(List<AnalyticsGroup> groups, AnalyticsSpec spec, IQueryable<Guid> projects,
        AnalyticsRange range, CancellationToken ct)
    {
        var date = spec.GroupBy.Single(d => d.Grain != null);
        var series = spec.GroupBy.SingleOrDefault(d => d.Grain == null);
        HashSet<string> seriesKeys = series == null ? [""] : groups.Select(g => g.GroupKey[series.Field]).ToHashSet();
        if (series != null)
        {
            var restrictions = spec.Filters.Where(f => f.Field == series.Field).Select(f => f.Values.ToHashSet()).ToArray();
            if (restrictions.Length > 0)
            {
                var allowed = restrictions[0];
                foreach (var set in restrictions.Skip(1)) allowed.IntersectWith(set);
                if (series.Field is "projectId" or "assigneeId" or "actorId")
                {
                    if (series.Field == "assigneeId" && allowed.Contains(AnalyticsSpecValidator.UnassignedKey))
                        seriesKeys.Add(AnalyticsSpecValidator.UnassignedKey);
                    var ids = allowed
                        .Where(value => series.Field != "assigneeId" || value != AnalyticsSpecValidator.UnassignedKey)
                        .Select(Guid.Parse)
                        .ToArray();
                    if (ids.Length > 0)
                    {
                        var accessible = series.Field == "projectId" ? projects : ScopedUsers(projects);
                        var filtered = await accessible.Where(id => ids.Contains(id)).ToListAsync(ct);
                        seriesKeys.UnionWith(filtered.Select(id => id.ToString("D")));
                    }
                }
                else seriesKeys.UnionWith(allowed);
            }
        }
        var existing = groups.Select(g => (g.GroupKey[date.Field], series == null ? "" : g.GroupKey[series.Field])).ToHashSet();
        var start = date.Grain == "week" ? AnalyticsSpecValidator.WeekStart(range.From) : range.From;
        var step = date.Grain == "week" ? 7 : 1;
        for (int day = start.DayNumber; day <= range.To.DayNumber; day += step)
        {
            var bucket = AnalyticsSpecValidator.Iso(DateOnly.FromDayNumber(day));
            foreach (var key in seriesKeys)
            {
                if (!existing.Add((bucket, key))) continue;
                GuardLimit(groups.Count + 1);
                var group = new Dictionary<string, string> { [date.Field] = bucket };
                if (series != null) group[series.Field] = key;
                groups.Add(Group(spec, group, 0, 0, 0m));
            }
        }
    }

    private IQueryable<Guid> ScopedUsers(IQueryable<Guid> projects) =>
        db.ProjectTasks.Where(t => t.AssigneeId != null && projects.Contains(t.ProjectId)).Select(t => t.AssigneeId!.Value)
            .Union(db.ProjectTaskEvents.Where(e => projects.Contains(e.ProjectId) && e.PointsDelta != null).Select(e => e.ActorId))
            .Union(access.HumanWriterGrants().Where(g => projects.Contains(g.ProjectId)).Select(g => g.UserId));

    private async Task LabelAsync(List<AnalyticsGroup> groups, IQueryable<Guid> projects, CancellationToken ct)
    {
        var projectIds = DimensionIds(groups, "projectId");
        var users = DimensionIds(groups, "assigneeId").Concat(DimensionIds(groups, "actorId")).Distinct().ToArray();
        var projectLabels = projectIds.Length == 0 ? [] : await db.Projects.AsNoTracking()
            .Where(p => projects.Contains(p.Id) && projectIds.Contains(p.Id)).Select(p => new { p.Id, p.Name })
            .ToDictionaryAsync(p => p.Id, p => p.Name, ct);
        var scopedUsers = ScopedUsers(projects);
        var userLabels = users.Length == 0 ? [] : await db.Owners.WithDisplayNames()
            .Where(u => users.Contains(u.Id) && scopedUsers.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
        foreach (var group in groups)
        {
            if (group.GroupKey.TryGetValue("projectId", out var project) && projectLabels.TryGetValue(Guid.Parse(project), out var name))
                group.Labels["projectId"] = name;
            if (group.GroupKey.TryGetValue("assigneeId", out var user))
            {
                if (user == AnalyticsSpecValidator.UnassignedKey) group.Labels["assigneeId"] = UserDisplayNames.Unassigned;
                else if (userLabels.TryGetValue(Guid.Parse(user), out var label)) group.Labels["assigneeId"] = label;
            }
            if (group.GroupKey.TryGetValue("actorId", out var actor) && userLabels.TryGetValue(Guid.Parse(actor), out var actorLabel))
                group.Labels["actorId"] = actorLabel;
        }
    }

    private static Guid[] DimensionIds(List<AnalyticsGroup> groups, string field) =>
        groups.Where(g => g.GroupKey.TryGetValue(field, out var value) && value != AnalyticsSpecValidator.UnassignedKey)
            .Select(g => Guid.Parse(g.GroupKey[field])).Distinct().ToArray();

    // Only validated dimensions enter the projection. Keeping UUIDs/dates typed preserves PostgreSQL grouping semantics.
    private static Expression<Func<Fact, Bucket>> BucketSelector(AnalyticsSpec spec)
    {
        var row = Expression.Parameter(typeof(Fact), "row");
        var bindings = new List<MemberBinding>();
        foreach (var dim in spec.GroupBy)
        {
            Expression value;
            string property;
            if (dim.Grain != null)
            {
                property = nameof(Bucket.Date);
                bool dateOnly = dim.Field == "dueDate";
                string method = dateOnly ? nameof(CairnDbContext.DateTruncDate) : nameof(CairnDbContext.DateTruncShanghai);
                value = Expression.Call(typeof(CairnDbContext), method, null, Expression.Constant(dim.Grain),
                    Expression.Property(row, dateOnly ? nameof(Fact.DueDate) : nameof(Fact.Timestamp)));
            }
            else
            {
                property = char.ToUpperInvariant(dim.Field[0]) + dim.Field[1..];
                value = Expression.Property(row, property);
            }
            bindings.Add(Expression.Bind(typeof(Bucket).GetProperty(property)!, value));
        }
        return Expression.Lambda<Func<Fact, Bucket>>(Expression.MemberInit(Expression.New(typeof(Bucket)), bindings), row);
    }

    private sealed class Bucket
    {
        public Guid ProjectId { get; set; }
        public Guid? AssigneeId { get; set; }
        public Guid ActorId { get; set; }
        public string Status { get; set; } = "";
        public string Component { get; set; } = "";
        public string Environment { get; set; } = "";
        public string Action { get; set; } = "";
        public string Outcome { get; set; } = "";
        public DateOnly Date { get; set; }
        public string Value(string field) => field switch
        {
            "projectId" => ProjectId.ToString("D"), "assigneeId" => AssigneeId?.ToString("D") ?? AnalyticsSpecValidator.UnassignedKey, "actorId" => ActorId.ToString("D"),
            "status" => Status, "component" => Component, "environment" => Environment, "action" => Action, "outcome" => Outcome,
            _ => AnalyticsSpecValidator.Iso(Date)
        };
    }

    private sealed class Fact
    {
        public Guid Id { get; init; }
        public long EventVersion { get; init; }
        public Guid ProjectId { get; init; }
        public Guid? AssigneeId { get; init; }
        public Guid ActorId { get; init; }
        public Guid ReleaseId { get; init; }
        public string Title { get; init; } = "";
        public string Status { get; init; } = "";
        public string Component { get; init; } = "";
        public string Version { get; init; } = "";
        public string Environment { get; init; } = "";
        public string Action { get; init; } = "";
        public string Outcome { get; init; } = "";
        public DateOnly? DueDate { get; init; }
        public DateTimeOffset Timestamp { get; init; }
        public decimal Amount { get; init; }
        public decimal? EstimatedPoints { get; init; }
        public decimal SpentPoints { get; init; }
        public decimal? PointsDelta { get; init; }
        public string? NoteSummary { get; init; }
        public bool Succeeded { get; init; }
    }
}
