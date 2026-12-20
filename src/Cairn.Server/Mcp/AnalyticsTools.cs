using System.ComponentModel;
using System.Text.Json.Nodes;
using Cairn.Server.Analytics;
using ModelContextProtocol.Server;

namespace Cairn.Server.Mcp;

[McpServerToolType]
public sealed class AnalyticsTools(ProjectAnalyticsQueryService query, AnalyticsDefinitionService definitions,
    ProjectAnalyticsCommandService commands, McpRequestContext ctx)
{
    [McpServerTool(Name = "analytics_catalog", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Discover report sources (incl. tasksCurrent story points & taskPointLogs), metrics, group dimensions, filters, date ranges and chart types for this scope.")]
    public async Task<object> AnalyticsCatalog(
        string scope,
        CancellationToken ct = default) =>
        await query.CatalogAsync(scope, ctx.RequireAuthorizationSubject(), ct);

    [McpServerTool(Name = "analytics_templates", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("List curated built-in report templates (9) and dashboard templates (3) for delivery progress, Story Points workload, and release quality.")]
    public async Task<object> AnalyticsTemplates(
        string scope,
        CancellationToken ct = default) =>
        await query.TemplatesAsync(scope, ctx.RequireAuthorizationSubject(), ct);

    [McpServerTool(Name = "analytics_template_run", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Execute a built-in report or dashboard template directly against the caller's visible data without saving. Returned runContext and spec support report_drilldown.")]
    public async Task<object> AnalyticsTemplateRun(
        string scope,
        [Description("Template kind: report or dashboard.")] string kind,
        [Description("Template key returned by analytics_templates.")] string templateKey,
        CancellationToken ct = default) =>
        kind switch
        {
            "report" => await query.RunReportTemplateAsync(scope, ctx.RequireAuthorizationSubject(), templateKey, ct),
            "dashboard" => await query.RunDashboardTemplateAsync(scope, ctx.RequireAuthorizationSubject(), templateKey, ct),
            _ => throw AnalyticsSpecValidator.Bad("kind")
        };

    [McpServerTool(Name = "report_create_from_template", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Create a saved report in the specified scope from a built-in report template. Omit name to use the template's default name.")]
    public async Task<object> ReportCreateFromTemplate(
        string scope,
        Guid clientRequestId,
        string templateKey,
        string? name = null,
        CancellationToken ct = default) =>
        (await commands.CreateFromTemplateAsync(scope, AnalyticsDefinitionKind.Report, ctx.Source,
            TrackingToolJson.Command(new { clientRequestId, templateKey, name }), ct)).Body;

    [McpServerTool(Name = "dashboard_create_from_template", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Atomically create a saved dashboard and all its constituent reports in the specified scope from a built-in dashboard template. Omit name to use the template's default name.")]
    public async Task<object> DashboardCreateFromTemplate(
        string scope,
        Guid clientRequestId,
        string templateKey,
        string? name = null,
        CancellationToken ct = default) =>
        (await commands.CreateFromTemplateAsync(scope, AnalyticsDefinitionKind.Dashboard, ctx.Source,
            TrackingToolJson.Command(new { clientRequestId, templateKey, name }), ct)).Body;

    [McpServerTool(Name = "report_preview", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Execute a temporary definition and obtain grouped values and a runContext for drilldown.")]
    public async Task<object> ReportPreview(
        string scope,
        [Description("Version 1 definition with schemaVersion, source, metric and presentation. Discover grouping, filters and time ranges through analytics_catalog.")] JsonObject spec,
        CancellationToken ct = default) =>
        await query.PreviewAsync(scope, ctx.RequireAuthorizationSubject(), TrackingToolJson.Command(spec), ct);

    [McpServerTool(Name = "report_drilldown", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Inspect current records contributing to a result. Supply reportId plus definitionVersion, or the preview spec.")]
    public async Task<object> ReportDrilldown(
        string scope,
        string runContext,
        [Description("Exact key from a result group, or an empty object for totals.")] JsonObject groupKey,
        Guid? reportId = null,
        long? definitionVersion = null,
        JsonObject? spec = null,
        string? ratioPart = null,
        string? cursor = null,
        int? limit = null,
        CancellationToken ct = default) =>
        await query.DrillAsync(scope, ctx.RequireAuthorizationSubject(), new(runContext, TrackingToolJson.Command(groupKey), reportId,
            definitionVersion, spec == null ? null : TrackingToolJson.Command(spec), ratioPart, cursor, limit), ct);

    [McpServerTool(Name = "report_list", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Page saved report definitions in a project or the current user’s personal scope.")]
    public async Task<object> ReportList(
        string scope,
        string? q = null,
        string? cursor = null,
        int? limit = null,
        CancellationToken ct = default) =>
        await definitions.ListAsync(scope, AnalyticsDefinitionKind.Report, ctx.RequireAuthorizationSubject(), q, cursor, limit, ct);

    [McpServerTool(Name = "report_get", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Get a canonical report definition together with its current ifMatch and webUrl.")]
    public async Task<object> ReportGet(
        string scope,
        Guid reportId,
        CancellationToken ct = default) =>
        await Definition(scope, AnalyticsDefinitionKind.Report, reportId, ct);

    [McpServerTool(Name = "report_create", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Save a versioned report in the specified scope.")]
    public async Task<object> ReportCreate(
        string scope,
        Guid clientRequestId,
        string name,
        [Description("Version 1 definition with schemaVersion, source, metric and presentation. Discover grouping, filters and time ranges through analytics_catalog.")] JsonObject spec,
        CancellationToken ct = default) =>
        (await commands.CreateAsync(scope, AnalyticsDefinitionKind.Report, ctx.Source,
            TrackingToolJson.Command(new { clientRequestId, name, spec }), ct)).Body;

    [McpServerTool(Name = "report_update", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Replace the saved report definition using its observed ifMatch.")]
    public async Task<object> ReportUpdate(
        string scope,
        Guid reportId,
        string ifMatch,
        Guid clientRequestId,
        string name,
        [Description("Version 1 definition with schemaVersion, source, metric and presentation. Discover grouping, filters and time ranges through analytics_catalog.")] JsonObject spec,
        CancellationToken ct = default) =>
        (await commands.UpdateAsync(scope, AnalyticsDefinitionKind.Report, reportId, ctx.Source, ifMatch,
            TrackingToolJson.Command(new { clientRequestId, name, spec }), ct)).Body;

    [McpServerTool(Name = "report_delete", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("Delete a saved report. A report_in_use error identifies dashboards that reference it.")]
    public async Task<object> ReportDelete(
        string scope,
        Guid reportId,
        string ifMatch,
        Guid clientRequestId,
        CancellationToken ct = default) =>
        (await commands.DeleteAsync(scope, AnalyticsDefinitionKind.Report, reportId, ctx.Source, ifMatch, clientRequestId, ct)).Body;

    [McpServerTool(Name = "report_run", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Execute the saved report against the caller’s currently visible data.")]
    public async Task<object> ReportRun(
        string scope,
        Guid reportId,
        CancellationToken ct = default) =>
        await query.RunReportAsync(scope, ctx.RequireAuthorizationSubject(), reportId, ct);

    [McpServerTool(Name = "dashboard_list", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Page saved dashboard definitions in a project or the current user’s personal scope.")]
    public async Task<object> DashboardList(
        string scope,
        string? q = null,
        string? cursor = null,
        int? limit = null,
        CancellationToken ct = default) =>
        await definitions.ListAsync(scope, AnalyticsDefinitionKind.Dashboard, ctx.RequireAuthorizationSubject(), q, cursor, limit, ct);

    [McpServerTool(Name = "dashboard_get", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Get a canonical dashboard definition together with its current ifMatch and webUrl.")]
    public async Task<object> DashboardGet(
        string scope,
        Guid dashboardId,
        CancellationToken ct = default) =>
        await Definition(scope, AnalyticsDefinitionKind.Dashboard, dashboardId, ct);

    [McpServerTool(Name = "dashboard_create", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Create a dashboard and its inline reports atomically. Reuse earlier reports by ID.")]
    public async Task<object> DashboardCreate(
        string scope,
        Guid clientRequestId,
        string name,
        [Description("One to twelve cards in display order. Use reportId, or clientKey and newReport { name, spec }. Optional title; preserve cardId to edit or reorder.")] JsonObject[] cards,
        CancellationToken ct = default) =>
        (await commands.CreateAsync(scope, AnalyticsDefinitionKind.Dashboard, ctx.Source,
            TrackingToolJson.Command(new { clientRequestId, name, cards }), ct)).Body;

    [McpServerTool(Name = "dashboard_update", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Replace the saved dashboard definition using its observed ifMatch.")]
    public async Task<object> DashboardUpdate(
        string scope,
        Guid dashboardId,
        string ifMatch,
        Guid clientRequestId,
        string name,
        [Description("One to twelve cards in display order. Use reportId, or clientKey and newReport { name, spec }. Optional title; preserve cardId to edit or reorder.")] JsonObject[] cards,
        CancellationToken ct = default) =>
        (await commands.UpdateAsync(scope, AnalyticsDefinitionKind.Dashboard, dashboardId, ctx.Source, ifMatch,
            TrackingToolJson.Command(new { clientRequestId, name, cards }), ct)).Body;

    [McpServerTool(Name = "dashboard_delete", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("Delete a saved dashboard. Its reports remain independently available.")]
    public async Task<object> DashboardDelete(
        string scope,
        Guid dashboardId,
        string ifMatch,
        Guid clientRequestId,
        CancellationToken ct = default) =>
        (await commands.DeleteAsync(scope, AnalyticsDefinitionKind.Dashboard, dashboardId, ctx.Source, ifMatch, clientRequestId, ct)).Body;

    [McpServerTool(Name = "dashboard_run", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Execute the saved dashboard against the caller’s currently visible data.")]
    public async Task<object> DashboardRun(
        string scope,
        Guid dashboardId,
        CancellationToken ct = default) =>
        await query.RunDashboardAsync(scope, ctx.RequireAuthorizationSubject(), dashboardId, ct);

    private async Task<object> Definition(string scope, AnalyticsDefinitionKind kind, Guid id, CancellationToken ct)
    {
        var result = await definitions.GetAsync(scope, kind, id, ctx.RequireAuthorizationSubject(), ct);
        return TrackingToolJson.WithMatch(result.Body, result.Etag, result.WebUrl);
    }
}
