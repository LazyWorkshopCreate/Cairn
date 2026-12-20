namespace Cairn.Server.Analytics;

public static class AnalyticsCatalog
{
    internal sealed record Metric(string Source, string Name, string DateField, string[] GroupFields, string[] FilterFields);

    private static readonly string[] TaskFields = ["projectId", "status", "assigneeId", "dueDate"];
    private static readonly string[] PointLogGroupFields = ["projectId", "assigneeId", "actorId", "recordedAt"];
    private static readonly string[] PointLogFilterFields = ["projectId", "assigneeId", "actorId", "status", "recordedAt"];
    private static readonly string[] VersionFields = ["projectId", "component", "registeredAt"];
    private static readonly string[] AttemptFields = ["projectId", "component", "environment", "action", "outcome", "occurredAt"];
    private static readonly string[] RatioFields = ["projectId", "component", "environment", "occurredAt"];

    internal static readonly Metric[] Metrics =
    [
        new("tasksCurrent", "taskCount", "dueDate", TaskFields, TaskFields),
        new("tasksCurrent", "openTaskCount", "dueDate", TaskFields, TaskFields),
        new("tasksCurrent", "overdueTaskCount", "dueDate", TaskFields, TaskFields),
        new("tasksCurrent", "estimatedPoints", "dueDate", TaskFields, TaskFields),
        new("tasksCurrent", "spentPoints", "dueDate", TaskFields, TaskFields),
        new("tasksCurrent", "remainingPoints", "dueDate", TaskFields, TaskFields),
        new("taskPointLogs", "consumedPoints", "recordedAt", PointLogGroupFields, PointLogFilterFields),
        new("softwareVersions", "versionCount", "registeredAt", VersionFields, [..VersionFields, "version"]),
        new("releaseAttempts", "attemptCount", "occurredAt", AttemptFields, AttemptFields),
        new("releaseAttempts", "deploymentSuccessRate", "occurredAt", RatioFields, [..RatioFields, "action"])
    ];

    public static object Get() => new
    {
        schemaVersion = 1,
        limits = new { maxDimensions = 2, maxFilters = 8, maxInValues = 50, maxGroups = 500, maxDays = 366, maxCompleteWeeks = 52 },
        businessTimeZone = "Asia/Shanghai",
        presentationRules = new
        {
            number = "zero_dimensions", bar = "one_categorical_dimension", line = "date_bucket_with_optional_category",
            table = "zero_to_two_dimensions", dateBucketRequiresTimeRange = true
        },
        metrics = Metrics.Select(m => new
        {
            source = m.Source, metric = m.Name, groupBy = m.GroupFields, filters = m.FilterFields,
            dateField = m.DateField, grains = new[] { "day", "week" }, filterOperators = new[] { "eq", "in" },
            timeRanges = m.Source == "tasksCurrent" ? new[] { "from/to", "lastNDays", "nextNDays", "lastCompleteWeeks" }
                : new[] { "from/to", "lastNDays", "lastCompleteWeeks" },
            presentations = new[] { "number", "bar", "line", "table" },
            fixedFilters = m.Name == "deploymentSuccessRate" ? new[] { new { field = "action", op = "eq", value = "deploy" } } : [],
            limitation = m.Source == "tasksCurrent" ? "仅统计当前任务状态，无法还原历史时点的状态或逾期数。"
                : m.Source == "taskPointLogs" ? "按不可变进展点数流水净额汇总（含负数红字冲正）。"
                : m.Name == "deploymentSuccessRate" ? "仅统计部署，分子为成功部署，分母为所有部署。零分母显示无部署样本。" : null
        })
    };
}
