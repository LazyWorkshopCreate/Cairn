using System.Text.Json;
using Cairn.Server.Projects;

namespace Cairn.Server.Analytics;

public sealed record BuiltInReportTemplate(
    string TemplateKey,
    string Category,
    string Name,
    string Description,
    AnalyticsSpec ParsedSpec);

public sealed record BuiltInDashboardCardTemplate(
    string ReportTemplateKey,
    string? Title);

public sealed record BuiltInDashboardTemplate(
    string TemplateKey,
    string Category,
    string Name,
    string Description,
    BuiltInDashboardCardTemplate[] Cards);

public static class AnalyticsTemplates
{
    private static readonly Lazy<BuiltInReportTemplate[]> ReportsLazy = new(BuildReportTemplates);
    private static readonly Lazy<Dictionary<string, BuiltInReportTemplate>> ReportMapLazy =
        new(() => ReportsLazy.Value.ToDictionary(t => t.TemplateKey, StringComparer.Ordinal));
    private static readonly Lazy<BuiltInDashboardTemplate[]> DashboardsLazy = new(BuildDashboardTemplates);
    private static readonly Lazy<Dictionary<string, BuiltInDashboardTemplate>> DashboardMapLazy =
        new(() => DashboardsLazy.Value.ToDictionary(t => t.TemplateKey, StringComparer.Ordinal));

    public static IReadOnlyList<BuiltInReportTemplate> Reports => ReportsLazy.Value;
    public static IReadOnlyList<BuiltInDashboardTemplate> Dashboards => DashboardsLazy.Value;

    public static BuiltInReportTemplate RequireReport(string templateKey) =>
        !string.IsNullOrWhiteSpace(templateKey) && ReportMapLazy.Value.TryGetValue(templateKey, out var tpl)
            ? tpl
            : throw new TrackingException(404, "not_found", "templateKey");

    public static BuiltInDashboardTemplate RequireDashboard(string templateKey) =>
        !string.IsNullOrWhiteSpace(templateKey) && DashboardMapLazy.Value.TryGetValue(templateKey, out var tpl)
            ? tpl
            : throw new TrackingException(404, "not_found", "templateKey");

    public static object CatalogView() => new
    {
        reportTemplates = Reports.Select(r => new
        {
            templateKey = r.TemplateKey,
            category = r.Category,
            name = r.Name,
            description = r.Description,
            source = r.ParsedSpec.Source,
            metric = r.ParsedSpec.Metric,
            presentation = r.ParsedSpec.Presentation,
            spec = r.ParsedSpec.Canonical
        }).ToArray(),
        dashboardTemplates = Dashboards.Select(d => new
        {
            templateKey = d.TemplateKey,
            category = d.Category,
            name = d.Name,
            description = d.Description,
            cards = d.Cards.Select((c, idx) =>
            {
                var rep = RequireReport(c.ReportTemplateKey);
                return new
                {
                    position = idx,
                    reportTemplateKey = c.ReportTemplateKey,
                    title = c.Title ?? rep.Name,
                    reportName = rep.Name,
                    metric = rep.ParsedSpec.Metric,
                    presentation = rep.ParsedSpec.Presentation,
                    spec = rep.ParsedSpec.Canonical
                };
            }).ToArray()
        }).ToArray()
    };

    private static BuiltInReportTemplate Report(string key, string category, string name, string description, object specObj)
    {
        var raw = JsonSerializer.SerializeToElement(specObj);
        var parsed = AnalyticsSpecValidator.Validate(raw);
        return new(key, category, name, description, parsed);
    }

    private static BuiltInReportTemplate[] BuildReportTemplates() =>
    [
        Report(
            "tasks-by-status",
            "交付进度",
            "任务状态分布",
            "按当前工作流状态统计任务数量，快速掌握待办、进行中与已结项比例。",
            new
            {
                schemaVersion = 1,
                source = "tasksCurrent",
                metric = "taskCount",
                groupBy = new object[] { new { field = "status" } },
                filters = Array.Empty<object>(),
                presentation = "bar"
            }),
        Report(
            "overdue-by-project",
            "交付进度",
            "逾期任务按项目分布",
            "按项目统计当前未结且已逾期的任务数，支持下钻定位风险任务。",
            new
            {
                schemaVersion = 1,
                source = "tasksCurrent",
                metric = "overdueTaskCount",
                groupBy = new object[] { new { field = "projectId" } },
                filters = Array.Empty<object>(),
                presentation = "bar"
            }),
        Report(
            "upcoming-due-14d",
            "交付进度",
            "未来 14 天到期任务排期",
            "按天统计未来 14 天到期任务走势，提前识别交付高峰日。",
            new
            {
                schemaVersion = 1,
                source = "tasksCurrent",
                metric = "taskCount",
                groupBy = new object[] { new { field = "dueDate", grain = "day" } },
                filters = Array.Empty<object>(),
                timeRange = new { nextNDays = 14 },
                presentation = "line"
            }),
        Report(
            "workload-estimated-by-project",
            "工作量追踪",
            "项目预估工作量（点数）",
            "按项目汇总任务预估 Story Points。",
            new
            {
                schemaVersion = 1,
                source = "tasksCurrent",
                metric = "estimatedPoints",
                groupBy = new object[] { new { field = "projectId" } },
                filters = Array.Empty<object>(),
                presentation = "bar"
            }),
        Report(
            "workload-remaining-by-status",
            "工作量追踪",
            "按状态的剩余工作量（点数）",
            "按状态汇总当前任务剩余未消耗点数，辅助个人排期。",
            new
            {
                schemaVersion = 1,
                source = "tasksCurrent",
                metric = "remainingPoints",
                groupBy = new object[] { new { field = "status" } },
                filters = Array.Empty<object>(),
                presentation = "bar"
            }),
        Report(
            "unassigned-backlog",
            "工作量追踪",
            "未分配待办",
            "按项目查看尚未分配的未结任务。",
            new
            {
                schemaVersion = 1,
                source = "tasksCurrent",
                metric = "openTaskCount",
                groupBy = new object[] { new { field = "projectId" } },
                filters = new object[] { new { field = "assigneeId", op = "eq", value = "unassigned" } },
                presentation = "bar"
            }),
        Report(
            "workload-consumed-trend-4w",
            "工作量追踪",
            "近 4 周工作量消耗趋势（按周）",
            "按周汇总近 28 天（含本周）净消耗点数（含红字冲正轧差），衡量团队迭代吞吐速率。",
            new
            {
                schemaVersion = 1,
                source = "taskPointLogs",
                metric = "consumedPoints",
                groupBy = new object[] { new { field = "recordedAt", grain = "week" } },
                filters = Array.Empty<object>(),
                timeRange = new { lastNDays = 28 },
                presentation = "line"
            }),
        Report(
            "workload-consumed-daily-14d",
            "工作量追踪",
            "近 14 天工作量消耗趋势（按天）",
            "按天追踪近 14 天净消耗点数，支持下钻核对每笔消耗与冲正记录。",
            new
            {
                schemaVersion = 1,
                source = "taskPointLogs",
                metric = "consumedPoints",
                groupBy = new object[] { new { field = "recordedAt", grain = "day" } },
                filters = Array.Empty<object>(),
                timeRange = new { lastNDays = 14 },
                presentation = "line"
            }),
        Report(
            "release-success-rate-4w",
            "发布质量",
            "近 4 周生产部署成功率趋势",
            "按周统计近 28 天（含本周）生产环境（production）部署成功率，支持分子/分母下钻。",
            new
            {
                schemaVersion = 1,
                source = "releaseAttempts",
                metric = "deploymentSuccessRate",
                groupBy = new object[] { new { field = "occurredAt", grain = "week" } },
                filters = new object[] { new { field = "environment", op = "eq", value = "production" } },
                timeRange = new { lastNDays = 28 },
                presentation = "line"
            }),
        Report(
            "release-frequency-4w",
            "发布质量",
            "近 4 周软件版本登记趋势",
            "按周统计近 28 天（含本周）软件版本发布频次，反映团队持续交付节奏。",
            new
            {
                schemaVersion = 1,
                source = "softwareVersions",
                metric = "versionCount",
                groupBy = new object[] { new { field = "registeredAt", grain = "week" } },
                filters = Array.Empty<object>(),
                timeRange = new { lastNDays = 28 },
                presentation = "line"
            })
    ];

    private static BuiltInDashboardTemplate[] BuildDashboardTemplates()
    {
        var templates = new BuiltInDashboardTemplate[]
        {
            new(
                "weekly-delivery-overview",
                "交付进度",
                "研发交付周会总览",
                "面向研发周会与项目例会，集中展示任务状态分布、逾期风险、近两周到期排期与生产部署成功率。",
                [
                    new("tasks-by-status", "任务状态分布"),
                    new("overdue-by-project", "逾期任务按项目分布"),
                    new("upcoming-due-14d", "未来 14 天到期排期"),
                    new("release-success-rate-4w", "近 4 周生产部署成功率")
                ]),
            new(
                "workload-and-burn-tracker",
                "工作量追踪",
                "工作量与消耗追踪看板",
                "聚焦 Story Points 负荷与燃尽节奏，覆盖项目预估点数、各状态剩余点数、未分配待办及按周、按天净消耗趋势。",
                [
                    new("workload-estimated-by-project", "项目预估点数（点数）"),
                    new("workload-remaining-by-status", "按状态的剩余工作量（点数）"),
                    new("unassigned-backlog", "未分配待办"),
                    new("workload-consumed-trend-4w", "近 4 周消耗趋势（按周）"),
                    new("workload-consumed-daily-14d", "近 14 天消耗趋势（按天）")
                ]),
            new(
                "release-quality-monitor",
                "发布质量",
                "发布质量与运维效能看板",
                "持续监控生产部署成功率、版本发布节奏与当前逾期任务压力。",
                [
                    new("release-success-rate-4w", "生产部署成功率趋势"),
                    new("release-frequency-4w", "软件版本发布频次"),
                    new("overdue-by-project", "当前逾期任务分布")
                ])
        };

        // Fail fast if any dashboard card references a non-existent report template.
        foreach (var d in templates)
            foreach (var c in d.Cards)
                _ = RequireReport(c.ReportTemplateKey);

        return templates;
    }
}
