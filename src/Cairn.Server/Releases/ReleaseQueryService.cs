using System.Data;
using Cairn.Server.Data;
using Cairn.Server.Identity;
using Cairn.Server.Projects;
using Cairn.Server.Sites;
using Cairn.Server.Tasks;
using Microsoft.EntityFrameworkCore;

using Cairn.Server.Mcp;

namespace Cairn.Server.Releases;

public sealed class ReleaseQueryService(CairnDbContext db, ProjectAccessService access, TaskCursor cursors,
    CanonicalUrlBuilder urls)
{
    public async Task<object> ListAsync(string scope, Guid viewerId, ReleaseListOptions options, CancellationToken ct,
        bool includeRestrictedSites = false)
    {
        var root = TaskQueryService.ParseScope(scope);
        var limit = PageSize(options.Limit);
        var component = NormalizeFilter(options.Component, "component", true);
        var version = NormalizeFilter(options.Version, "version", false);
        var context = TrackingWrite.IntentHash("releases-list", viewerId, new { root, component, version,
            options.IncludeDescendants, options.IncludeVoided });
        var after = cursors.Decode(options.Cursor, context);
        await using var read = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var projects = access.ProjectsFor(viewerId);
        if (root is Guid id)
        {
            if (!await projects.AnyAsync(p => p.Id == id, ct)) throw Missing();
            projects = options.IncludeDescendants ? projects.Where(p => db.ProjectClosures.Any(
                c => c.AncestorId == id && c.DescendantId == p.Id)) : projects.Where(p => p.Id == id);
        }
        var releases = db.SoftwareReleases.AsNoTracking().Where(r => options.IncludeVoided || r.VoidedAt == null);
        if (component != null) releases = releases.Where(r => r.ComponentKey == component);
        if (version != null) releases = releases.Where(r => r.VersionKey == version);
        if (after != null)
            releases = releases.Where(r => r.RegisteredAt < after.RegisteredAt
                || (r.RegisteredAt == after.RegisteredAt && r.Id.CompareTo(after.Id) < 0));
        var items = await Summaries(releases, projects, viewerId, includeRestrictedSites)
            .OrderByDescending(r => r.RegisteredAt).ThenByDescending(r => r.ReleaseId).Take(limit + 1).ToListAsync(ct);
        string? nextCursor = null;
        if (items.Count > limit)
        {
            items.RemoveAt(limit);
            nextCursor = cursors.Encode(new(context, items[^1].ReleaseId, RegisteredAt: items[^1].RegisteredAt));
        }
        if (items.Count > 0)
        {
            var releaseIds = items.Select(r => r.ReleaseId).ToArray();
            var effective = ReleaseFacts.EffectiveResults(db).Where(e => releaseIds.Contains(e.ReleaseId));
            var latestIds = effective
                .GroupBy(e => new { e.ReleaseId, e.EnvironmentKey })
                .Select(g => g.OrderByDescending(e => e.OccurredAt).ThenByDescending(e => e.RootSeq).Select(e => e.Id).First());
            var latestEnvs = await db.SoftwareReleaseEntries.AsNoTracking()
                .Where(e => latestIds.Contains(e.Id))
                .OrderBy(e => e.Environment).ThenBy(e => e.Id)
                .Select(e => new { e.ReleaseId, e.Environment, e.Action, e.Outcome, e.OccurredAt })
                .ToListAsync(ct);
            var envLookup = latestEnvs.ToLookup(
                e => e.ReleaseId,
                e => new ReleaseEnvironmentSummary(e.Environment!, e.Action!, e.Outcome!, e.OccurredAt!.Value));
            items = items.Select(r => r with { LatestEnvironments = envLookup[r.ReleaseId].ToArray() }).ToList();
        }
        await read.CommitAsync(ct);
        return new { items, nextCursor };
    }

    public async Task<object> GetAsync(Guid projectId, Guid releaseId, Guid viewerId, string? taskCursor, CancellationToken ct,
        bool includeRestrictedSites = false)
    {
        await using var read = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var visible = access.ProjectsFor(viewerId);
        var summary = await Summaries(db.SoftwareReleases.Where(r => r.Id == releaseId && r.ProjectId == projectId),
            visible, viewerId, includeRestrictedSites).SingleOrDefaultAsync(ct) ?? throw Missing();
        var effective = ReleaseFacts.EffectiveResults(db).Where(e => e.ReleaseId == releaseId);
        var latestIds = effective.GroupBy(e => e.EnvironmentKey).Select(g => g
            .OrderByDescending(e => e.OccurredAt).ThenByDescending(e => e.RootSeq).Select(e => e.Id).First());
        var latest = await Entries(db.SoftwareReleaseEntries.Where(e => latestIds.Contains(e.Id)))
            .OrderBy(e => e.Environment).ToListAsync(ct);
        summary = summary with
        {
            LatestEnvironments = latest.Select(e =>
                new ReleaseEnvironmentSummary(e.Environment!, e.Action!, e.Outcome!, e.OccurredAt!.Value)).ToArray()
        };

        var context = TrackingWrite.IntentHash("release-linked-tasks", viewerId, new { projectId, releaseId });
        var after = cursors.Decode(taskCursor, context);
        var links = db.TaskReferences.AsNoTracking().Where(r => r.ReleaseId == releaseId && r.Kind == "release"
            && r.RemovedVersion == null && visible.Any(p => p.Id == r.ProjectId));
        var taskIds = links.Select(r => r.TaskId).Distinct();
        var total = await taskIds.CountAsync(ct);
        var tasks = from task in db.ProjectTasks.AsNoTracking()
                    join project in visible on task.ProjectId equals project.Id
                    join person in db.Owners.WithDisplayNames() on task.AssigneeId equals person.Id into people
                    from assignee in people.DefaultIfEmpty()
                    where taskIds.Contains(task.Id)
                    select new { task.Id, task.ProjectId, ProjectName = project.Name, task.Title,
                        task.Status, task.AssigneeId, DisplayName = assignee.DisplayName ?? UserDisplayNames.Unassigned, task.DueDate };
        if (after != null) tasks = tasks.Where(t => t.Id.CompareTo(after.Id) > 0);
        const int size = 30;
        var page = await tasks.OrderBy(t => t.Id).Take(size + 1).ToListAsync(ct);
        string? next = null;
        if (page.Count > size)
        {
            page.RemoveAt(size);
            next = cursors.Encode(new(context, page[^1].Id));
        }
        var pageIds = page.Select(t => t.Id).ToArray();
        var pageLinks = await links.Where(r => pageIds.Contains(r.TaskId))
            .Select(r => new { r.TaskId, r.ResultId }).ToListAsync(ct);
        var grouped = pageLinks.ToLookup(r => r.TaskId, r => r.ResultId);
        var linkedTasks = page.Select(t => new LinkedReleaseTask(t.Id, t.ProjectId, t.ProjectName, t.Title, t.Status,
            t.AssigneeId, t.DisplayName, t.DueDate, urls.Build($"/tasks/{t.ProjectId:D}/{t.Id:D}"), grouped[t.Id].Contains(null),
            grouped[t.Id].Where(id => id.HasValue).Select(id => id!.Value).Distinct().Order().ToArray())).ToArray();
        await read.CommitAsync(ct);
        return new ReleaseDetail(summary, latest, linkedTasks, total, next);
    }

    public async Task<object> ResultsAsync(Guid projectId, Guid releaseId, Guid viewerId, string? environment,
        string? cursor, int? limit, CancellationToken ct)
    {
        var size = PageSize(limit);
        var env = NormalizeFilter(environment, "environment", true);
        var context = TrackingWrite.IntentHash("release-results", viewerId, new { projectId, releaseId, env });
        var after = cursors.Decode(cursor, context);
        await using var read = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await RequireReleaseAsync(projectId, releaseId, viewerId, ct);
        var entries = db.SoftwareReleaseEntries.AsNoTracking().Where(e => e.ReleaseId == releaseId);
        if (env != null) entries = entries.Where(e => e.EnvironmentKey == env);
        if (after != null) entries = entries.Where(e => e.Seq < after.EntrySequence);
        var items = await Entries(entries).OrderByDescending(e => e.Seq).Take(size + 1).ToListAsync(ct);
        string? nextCursor = null;
        if (items.Count > size)
        {
            items.RemoveAt(size);
            nextCursor = cursors.Encode(new(context, items[^1].EntryId, EntrySequence: items[^1].Seq));
        }
        await read.CommitAsync(ct);
        // The requested project/release are already authorization-checked by RequireReleaseAsync;
        // echoing them lets a projector that receives a paged history page resolve rollback labels
        // without guessing from page-local rows.
        return new { projectId, releaseId, items, nextCursor };
    }

    public async Task<object> ResultAsync(Guid projectId, Guid releaseId, Guid resultId, Guid viewerId, CancellationToken ct)
    {
        var visible = access.ProjectsFor(viewerId);
        return await Entries(db.SoftwareReleaseEntries.Where(e => e.Id == resultId && e.ReleaseId == releaseId
            && e.ProjectId == projectId && visible.Any(p => p.Id == e.ProjectId))).SingleOrDefaultAsync(ct) ?? throw Missing();
    }

    private IQueryable<ReleaseSummary> Summaries(IQueryable<SoftwareRelease> releases, IQueryable<Project> projects,
        Guid viewerId, bool includeRestrictedSites)
    {
        var origin = urls.Origin;
        var people = db.Owners.WithDisplayNames();
        var readableSites = SiteAccessService.ReadableBy(db, viewerId);
        return from r in releases
               join project in projects on r.ProjectId equals project.Id
               join site in readableSites on r.SiteId equals site.Id into sites
               from site in sites.DefaultIfEmpty()
               select new ReleaseSummary
               {
                   UrlOrigin = origin, ProjectId = project.Id, ProjectName = project.Name, ReleaseId = r.Id, Component = r.Component,
                   Version = r.VersionLabel, RegisteredAt = r.RegisteredAt, RegisteredBy = r.RegisteredBy,
                   RegisteredByDisplayName = people.Where(u => u.Id == r.RegisteredBy).Select(u => u.DisplayName).FirstOrDefault(),
                   VoidedByDisplayName = people.Where(u => u.Id == r.VoidedBy).Select(u => u.DisplayName).FirstOrDefault(),
                   Channel = r.Channel, ClientId = r.ClientId, VoidedAt = r.VoidedAt, VoidedBy = r.VoidedBy,
                   VoidReason = r.VoidReason, LastEntrySeq = r.LastEntrySeq, SiteId = (Guid?)site.Id,
                   SiteTitle = site.Title, SiteRestricted = r.SiteId != null && site == null
               };
    }

    private IQueryable<ReleaseEntryView> Entries(IQueryable<SoftwareReleaseEntry> source)
    {
        var origin = urls.Origin;
        var people = db.Owners.WithDisplayNames();
        return source.Select(e =>
        new ReleaseEntryView
        {
            UrlOrigin = origin,
            ActorDisplayName = people.Where(u => u.Id == e.ActorId).Select(u => u.DisplayName).FirstOrDefault(),
            ProjectId = e.ProjectId, ReleaseId = e.ReleaseId, EntryId = e.Id, Kind = e.Kind, Seq = e.Seq,
            ActorId = e.ActorId, Channel = e.Channel, ClientId = e.ClientId, RecordedAt = e.RecordedAt,
            OccurredAt = e.OccurredAt, Environment = e.Environment, Action = e.Action, Outcome = e.Outcome,
            CiUrl = e.CiUrl, Note = e.Note, RollbackToReleaseId = e.RollbackToReleaseId, AttemptKey = e.AttemptKey,
            SupersedesId = e.SupersedesId, CorrectionReason = e.CorrectionReason, ReplacesVoidId = e.ReplacesVoidId,
            RootSeq = e.RootSeq, IsVoided = e.Kind == "void" || e.Kind == "void_release" || e.RootSeq != null
                && db.SoftwareReleaseEntries.Any(v => v.ReleaseId == e.ReleaseId && v.RootSeq == e.RootSeq && v.Kind == "void"),
            IsSuperseded = db.SoftwareReleaseEntries.Any(next => next.ReleaseId == e.ReleaseId && next.SupersedesId == e.Id),
            // Exact effective-result predicate matching ReleaseFacts.EffectiveResults: a result row
            // of a non-voided release that has not been superseded by a correction or void chain.
            IsEffective = e.Kind == "result"
                && db.SoftwareReleases.Any(r => r.Id == e.ReleaseId && r.VoidedAt == null)
                && !db.SoftwareReleaseEntries.Any(next => next.ReleaseId == e.ReleaseId && next.SupersedesId == e.Id)
        });
    }

    private async Task RequireReleaseAsync(Guid projectId, Guid releaseId, Guid viewerId, CancellationToken ct)
    {
        var visible = access.ProjectsFor(viewerId);
        if (!await db.SoftwareReleases.AnyAsync(r => r.Id == releaseId && r.ProjectId == projectId
            && visible.Any(p => p.Id == r.ProjectId), ct)) throw Missing();
    }

    private static string? NormalizeFilter(string? value, string field, bool lower)
    {
        if (value?.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029') == true)
            throw new TrackingException(400, "validation_error", field);
        var key = value?.Trim().Normalize();
        return string.IsNullOrEmpty(key) ? null : lower ? key.ToLowerInvariant() : key;
    }

    private static int PageSize(int? limit) => limit is < 1 or > 100
        ? throw new TrackingException(400, "validation_error", "limit") : limit ?? 30;
    private static TrackingException Missing() => new(404, "not_found");
}
