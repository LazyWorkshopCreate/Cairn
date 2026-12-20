using System.Data;
using System.Text.Json;
using Cairn.Server.Data;
using Cairn.Server.Identity;
using Cairn.Server.Projects;
using Cairn.Server.Tasks;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Analytics;

public sealed class AnalyticsDefinitionService(CairnDbContext db, AnalyticsScopeService scopes, TaskCursor cursors, CanonicalUrlBuilder urls)
{
    internal static string Tag(AnalyticsDefinitionKind kind, Guid id, long version) =>
        $"\"{(kind == AnalyticsDefinitionKind.Report ? "report" : "dashboard")}-{id:D}-{version}\"";

    public static string Path(AnalyticsScope scope, AnalyticsDefinitionKind kind, Guid id) =>
        $"/tasks/{scope.ProjectId?.ToString("D") ?? "all"}/analytics/{(kind == AnalyticsDefinitionKind.Report ? "reports" : "dashboards")}/{id:D}";

    public async Task<AnalyticsDefinitionResult> GetAsync(string scope, AnalyticsDefinitionKind kind, Guid id,
        Guid actor, CancellationToken ct)
    {
        await using var read = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var resolved = await scopes.ResolveAsync(scope, actor, false, ct);
        JsonElement body;
        long version;
        if (kind == AnalyticsDefinitionKind.Report)
        {
            var report = await db.AnalyticsReports.AsNoTracking().SingleOrDefaultAsync(r =>
                r.ScopeKey == resolved.Key && r.Id == id, ct) ?? throw Missing();
            version = report.Version;
            body = JsonSerializer.SerializeToElement(new { id, report.Name, version, report.SchemaVersion,
                spec = JsonSerializer.Deserialize<JsonElement>(report.SpecJson) }, JsonSerializerOptions.Web);
        }
        else
        {
            var dashboard = await db.AnalyticsDashboards.AsNoTracking().SingleOrDefaultAsync(d =>
                d.ScopeKey == resolved.Key && d.Id == id, ct) ?? throw Missing();
            version = dashboard.Version;
            var cards = await db.AnalyticsDashboardCards.AsNoTracking().Where(c => c.ScopeKey == resolved.Key
                && c.DashboardId == id).OrderBy(c => c.Position)
                .Select(c => new AnalyticsCardView(c.CardId, c.Position, c.Title, c.ReportId)).ToListAsync(ct);
            body = JsonSerializer.SerializeToElement(new { id, dashboard.Name, version, cards }, JsonSerializerOptions.Web);
        }
        await read.CommitAsync(ct);
        return new(body, Tag(kind, id, version), urls.Build(Path(resolved, kind, id)));
    }

    public async Task<object> ListAsync(string scope, AnalyticsDefinitionKind kind, Guid actor, string? q,
        string? cursor, int? limit, CancellationToken ct)
    {
        if (limit is < 1 or > 100) throw new TrackingException(400, "validation_error", "limit");
        if (q?.Any(char.IsControl) == true) throw new TrackingException(400, "validation_error", "q");
        var size = limit ?? 30;
        var keyword = q?.Trim().Normalize();
        await using var read = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var resolved = await scopes.ResolveAsync(scope, actor, false, ct);
        var context = TrackingWrite.IntentHash("analytics-definitions", actor, new { resolved.Key, kind, keyword });
        var after = cursors.Decode(cursor, context);
        var query = kind == AnalyticsDefinitionKind.Report ? Summary(db.AnalyticsReports, resolved.Key)
            : Summary(db.AnalyticsDashboards, resolved.Key);
        if (!string.IsNullOrEmpty(keyword))
        {
            var pattern = TrackingSearch.ContainsPattern(keyword);
            query = query.Where(r => EF.Functions.ILike(r.Name, pattern, "\\"));
        }
        if (after != null) query = query.Where(r => r.UpdatedAt < after.RegisteredAt
            || r.UpdatedAt == after.RegisteredAt && r.Id.CompareTo(after.Id) < 0);
        var page = await query.OrderByDescending(r => r.UpdatedAt).ThenByDescending(r => r.Id).Take(size + 1).ToListAsync(ct);
        string? nextCursor = null;
        if (page.Count > size)
        {
            page.RemoveAt(size);
            nextCursor = cursors.Encode(new(context, page[^1].Id, RegisteredAt: page[^1].UpdatedAt));
        }
        await read.CommitAsync(ct);
        return new { items = page.Select(r => new { r.Id, r.Name, r.Version, r.UpdatedAt,
            webUrl = urls.Build(Path(resolved, kind, r.Id)) }), nextCursor };
    }

    private sealed class ListRow
    {
        public Guid Id { get; init; }
        public required string Name { get; init; }
        public long Version { get; init; }
        public DateTimeOffset UpdatedAt { get; init; }
    }

    private static IQueryable<ListRow> Summary<T>(IQueryable<T> rows, string key) where T : AnalyticsDefinition =>
        rows.Where(d => d.ScopeKey == key).Select(d => new ListRow
            { Id = d.Id, Name = d.Name, Version = d.Version, UpdatedAt = d.UpdatedAt });

    private static TrackingException Missing() => new(404, "not_found");
}
