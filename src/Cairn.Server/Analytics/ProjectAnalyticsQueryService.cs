using System.Data;
using System.Text.Json;
using Cairn.Server.Data;
using Cairn.Server.Identity;
using Npgsql;
using Cairn.Server.Projects;
using Cairn.Server.Tasks;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Analytics;

public sealed record AnalyticsDrillRequest(string? RunContext, JsonElement GroupKey, Guid? ReportId = null,
    long? DefinitionVersion = null, JsonElement? Spec = null, string? RatioPart = null, string? Cursor = null, int? Limit = null);

public sealed class ProjectAnalyticsQueryService(CairnDbContext db, AnalyticsScopeService scopes,
    AnalyticsFactsService facts, AnalyticsRunContext contexts, AnalyticsExecutionGuard guard, TimeProvider time,
    CanonicalUrlBuilder urls)
{
    private static readonly string[] DrillFields = AnalyticsCatalog.Metrics.SelectMany(metric => metric.GroupFields)
        .Distinct().ToArray();

    public async Task<object> CatalogAsync(string scope, Guid actor, CancellationToken ct)
    {
        await scopes.ResolveAsync(scope, actor, false, ct);
        return AnalyticsCatalog.Get();
    }

    public async Task<object> TemplatesAsync(string scope, Guid actor, CancellationToken ct)
    {
        await scopes.ResolveAsync(scope, actor, false, ct);
        return AnalyticsTemplates.CatalogView();
    }

    public Task<object> RunReportTemplateAsync(string scope, Guid actor, string templateKey, CancellationToken ct)
    {
        var template = AnalyticsTemplates.RequireReport(templateKey);
        return ReadAsync(scope, actor, AnalyticsExecutionGuard.ReportBudget, async (data, instant, token) =>
        {
            var day = ShanghaiBusinessClock.ToBusinessDate(instant);
            var result = await facts.AggregateAsync(template.ParsedSpec, scopes.VisibleProjects(data), day, token);
            var view = RunOutput(data, instant, template.ParsedSpec, result, null);
            view["templateKey"] = template.TemplateKey;
            view["category"] = template.Category;
            view["name"] = template.Name;
            view["description"] = template.Description;
            view["spec"] = template.ParsedSpec.Canonical;
            return view;
        }, ct);
    }

    public Task<object> RunDashboardTemplateAsync(string scope, Guid actor, string templateKey, CancellationToken ct)
    {
        var template = AnalyticsTemplates.RequireDashboard(templateKey);
        return ReadAsync(scope, actor, AnalyticsExecutionGuard.DashboardBudget, async (data, instant, token) =>
        {
            var day = ShanghaiBusinessClock.ToBusinessDate(instant);
            var results = new List<object>(template.Cards.Length);
            var computed = new Dictionary<string, (BuiltInReportTemplate Report, AnalyticsAggregation Result)>(StringComparer.Ordinal);
            for (var index = 0; index < template.Cards.Length; index++)
            {
                var card = template.Cards[index];
                if (!computed.TryGetValue(card.ReportTemplateKey, out var value))
                {
                    var report = AnalyticsTemplates.RequireReport(card.ReportTemplateKey);
                    var aggregation = await facts.AggregateAsync(report.ParsedSpec, scopes.VisibleProjects(data), day, token);
                    computed[card.ReportTemplateKey] = value = (report, aggregation);
                }
                var run = RunOutput(data, instant, value.Report.ParsedSpec, value.Result, null);
                run["templateKey"] = value.Report.TemplateKey;
                run["name"] = value.Report.Name;
                run["spec"] = value.Report.ParsedSpec.Canonical;
                results.Add(new
                {
                    cardId = $"tpl-{index}-{card.ReportTemplateKey}",
                    position = index,
                    title = card.Title ?? value.Report.Name,
                    reportTemplateKey = card.ReportTemplateKey,
                    reportName = value.Report.Name,
                    spec = value.Report.ParsedSpec.Canonical,
                    result = run,
                    runContext = run["runContext"]
                });
            }
            return new
            {
                templateKey = template.TemplateKey,
                category = template.Category,
                name = template.Name,
                description = template.Description,
                asOf = instant,
                businessDate = day,
                cards = results
            };
        }, ct);
    }

    public Task<object> PreviewAsync(string scope, Guid actor, JsonElement spec, CancellationToken ct)
    {
        var parsed = AnalyticsSpecValidator.Validate(spec);
        return ReadAsync(scope, actor, AnalyticsExecutionGuard.ReportBudget, async (data, instant, token) =>
        {
            var day = ShanghaiBusinessClock.ToBusinessDate(instant);
            var result = await facts.AggregateAsync(parsed, scopes.VisibleProjects(data), day, token);
            return RunOutput(data, instant, parsed, result, null);
        }, ct);
    }

    public Task<object> RunReportAsync(string scope, Guid actor, Guid reportId, CancellationToken ct) =>
        ReadAsync(scope, actor, AnalyticsExecutionGuard.ReportBudget, async (data, instant, token) =>
        {
            var report = await ReportAsync(data, reportId, token);
            var spec = SavedSpec(report);
            var result = await facts.AggregateAsync(spec, scopes.VisibleProjects(data), ShanghaiBusinessClock.ToBusinessDate(instant), token);
            return RunOutput(data, instant, spec, result, report);
        }, ct);

    public Task<object> RunDashboardAsync(string scope, Guid actor, Guid dashboardId, CancellationToken ct) =>
        ReadAsync(scope, actor, AnalyticsExecutionGuard.DashboardBudget, async (data, instant, token) =>
        {
            var dashboard = await db.AnalyticsDashboards.AsNoTracking().SingleOrDefaultAsync(d =>
                d.ScopeKey == data.Key && d.Id == dashboardId, token) ?? throw Missing();
            var cards = await (from card in db.AnalyticsDashboardCards.AsNoTracking()
                               join report in db.AnalyticsReports.AsNoTracking() on card.ReportId equals report.Id
                               where card.DashboardId == dashboardId && card.ScopeKey == data.Key && report.ScopeKey == data.Key
                               orderby card.Position
                               select new { card.CardId, card.Position, card.Title, Report = report }).ToListAsync(token);
            var results = new List<object>(cards.Count);
            var computed = new Dictionary<Guid, (AnalyticsSpec Spec, AnalyticsAggregation Result)>();
            var day = ShanghaiBusinessClock.ToBusinessDate(instant);
            foreach (var card in cards)
            {
                if (!computed.TryGetValue(card.Report.Id, out var value))
                {
                    var spec = SavedSpec(card.Report);
                    var aggregation = await facts.AggregateAsync(spec, scopes.VisibleProjects(data), day, token);
                    computed[card.Report.Id] = value = (spec, aggregation);
                }
                var result = RunOutput(data, instant, value.Spec, value.Result, card.Report);
                results.Add(new { card.CardId, card.Position, card.Title, reportId = card.Report.Id,
                    reportName = card.Report.Name, result, runContext = result["runContext"] });
            }
            return new { dashboardId, dashboard.Name, definitionVersion = dashboard.Version, asOf = instant, businessDate = day,
                webUrl = urls.Build(AnalyticsDefinitionService.Path(data, AnalyticsDefinitionKind.Dashboard, dashboardId)), cards = results };
        }, ct);

    public Task<object> DrillAsync(string scope, Guid actor, AnalyticsDrillRequest request, CancellationToken ct)
    {
        if (request.Limit is < 1 or > 100) throw AnalyticsSpecValidator.Bad("limit");
        AnalyticsSpecValidator.CheckObject(request.GroupKey, "groupKey", DrillFields);
        var keys = request.GroupKey.EnumerateObject().ToArray();
        if (keys.Length > 2) throw AnalyticsSpecValidator.Bad("groupKey");
        foreach (var key in keys) AnalyticsSpecValidator.CheckDrillKeyValue(key.Name, key.Value);
        if (request.RatioPart is not (null or "numerator" or "denominator")) throw AnalyticsSpecValidator.Bad("ratioPart");
        if (string.IsNullOrWhiteSpace(request.RunContext)) throw AnalyticsSpecValidator.Bad("runContext");
        var run = contexts.Read(request.RunContext);
        if (run.ViewerId != actor) throw Missing();
        var suppliedFingerprint = request.Spec is { } supplied ? Fingerprint(AnalyticsSpecValidator.Validate(supplied)) : null;
        return ReadAsync(scope, actor, AnalyticsExecutionGuard.ReportBudget, async (data, instant, token) =>
        {
            if (run.ScopeKey != data.Key) throw Missing();
            var day = ShanghaiBusinessClock.ToBusinessDate(instant);
            if (run.BusinessDate != day || request.ReportId is { } id && id != run.ReportId ||
                request.DefinitionVersion is { } version && version != run.DefinitionVersion)
                throw Rerun();
            AnalyticsSpec spec;
            if (run.ReportId is Guid reportId)
            {
                var report = await ReportAsync(data, reportId, token);
                if (report.Version != run.DefinitionVersion) throw Rerun();
                spec = SavedSpec(report);
            }
            else spec = AnalyticsSpecValidator.Validate(run.TemporarySpec ?? throw Rerun());
            if (Fingerprint(spec) != run.Fingerprint || spec.ResolveRange(day) != run.Range ||
                suppliedFingerprint != null && suppliedFingerprint != run.Fingerprint)
                throw Rerun();
            var ratioPart = spec.IsRatio ? request.RatioPart ?? "denominator" : request.RatioPart;
            var queryHash = TrackingWrite.IntentHash("drill", actor, new { request.RunContext, request.GroupKey, ratioPart });
            var after = contexts.After(request.Cursor, queryHash);
            var page = await facts.DrillAsync(spec, scopes.VisibleProjects(data), day, request.GroupKey,
                ratioPart, after?.Id, request.Limit ?? 30, token, after?.Version);
            return new { asOf = instant, businessDate = day, resolvedRange = run.Range, page.Items,
                nextCursor = page.NextId is Guid next ? contexts.Page(queryHash, next, page.NextVersion) : null };
        }, ct);
    }

    private Dictionary<string, object?> RunOutput(AnalyticsScope data, DateTimeOffset instant, AnalyticsSpec spec,
        AnalyticsAggregation aggregate, AnalyticsReport? report)
    {
        var day = ShanghaiBusinessClock.ToBusinessDate(instant);
        var range = spec.ResolveRange(day);
        var binding = new ReportRunBinding(data.UserId, data.Key, day, range, Fingerprint(spec),
            report?.Id, report?.Version, report == null ? spec.Canonical : null);
        var view = new Dictionary<string, object?> {
            ["asOf"] = instant, ["businessDate"] = day, ["resolvedRange"] = range, ["source"] = spec.Source,
            ["metric"] = spec.Metric, ["presentation"] = spec.Presentation, ["groupBy"] = spec.Canonical.GetProperty("groupBy"),
            ["filters"] = spec.Canonical.GetProperty("filters"), ["columns"] = aggregate.Columns,
            ["groups"] = aggregate.Groups, ["totals"] = aggregate.Totals, ["runContext"] = contexts.Issue(binding)
        };
        if (report != null)
        {
            view["reportId"] = report.Id;
            view["name"] = report.Name;
            view["definitionVersion"] = report.Version;
            view["webUrl"] = urls.Build(AnalyticsDefinitionService.Path(data, AnalyticsDefinitionKind.Report, report.Id));
        }
        return view;
    }

    private async Task<object> ReadAsync(string scope, Guid actor, TimeSpan budget,
        Func<AnalyticsScope, DateTimeOffset, CancellationToken, Task<object>> action, CancellationToken ct)
    {
        _ = TaskQueryService.ParseScope(scope);
        try
        {
            return await guard.ExecuteAsync(actor, budget, async token =>
            {
                await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
                await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", token);
                var milliseconds = (int)budget.TotalMilliseconds;
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT set_config('statement_timeout', {milliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture)}, true)", token);
                var data = await scopes.ResolveAsync(scope, actor, false, token);
                var result = await action(data, time.GetUtcNow(), token);
                await snapshot.CommitAsync(token);
                return result;
            }, ct);
        }
        catch (AnalyticsExecutionException ex) { throw new TrackingException(ex.StatusCode, ex.Error); }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.QueryCanceled)
        {
            ct.ThrowIfCancellationRequested();
            throw new TrackingException(503, "analytics_timeout");
        }
    }

    private async Task<AnalyticsReport> ReportAsync(AnalyticsScope data, Guid id, CancellationToken ct) =>
        await db.AnalyticsReports.AsNoTracking().SingleOrDefaultAsync(r => r.ScopeKey == data.Key && r.Id == id, ct) ?? throw Missing();

    private static AnalyticsSpec SavedSpec(AnalyticsReport report)
    {
        using var json = JsonDocument.Parse(report.SpecJson);
        return AnalyticsSpecValidator.Validate(json.RootElement);
    }

    private static string Fingerprint(AnalyticsSpec spec) => TrackingWrite.IntentHash("report-spec", Guid.Empty, spec.Canonical);
    private static TrackingException Rerun() => new(409, "rerun_required");
    private static TrackingException Missing() => new(404, "not_found");
}
