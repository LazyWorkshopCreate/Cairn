namespace Cairn.Server.Analytics;

public abstract class AnalyticsDefinition
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string ScopeKind { get; set; } = string.Empty;
    public Guid? ProjectId { get; set; }
    public Guid? OwnerUserId { get; set; }
    public string ScopeKey { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public long Version { get; set; } = 1;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public Guid CreatedBy { get; set; }
    public Guid UpdatedBy { get; set; }
    public string CreatedChannel { get; set; } = string.Empty;
    public string UpdatedChannel { get; set; } = string.Empty;
    public string? ClientId { get; set; }
}

public sealed class AnalyticsReport : AnalyticsDefinition
{
    public int SchemaVersion { get; set; } = 1;
    public string SpecJson { get; set; } = "{}";
}

public sealed class AnalyticsDashboard : AnalyticsDefinition
{
}

public sealed class AnalyticsDashboardCard
{
    public Guid CardId { get; set; } = Guid.NewGuid();
    public string ScopeKey { get; set; } = string.Empty;
    public Guid DashboardId { get; set; }
    public Guid ReportId { get; set; }
    public int Position { get; set; }
    public string? Title { get; set; }
}

public sealed class AnalyticsCommand
{
    public string ScopeKey { get; set; } = string.Empty;
    public Guid ActorId { get; set; }
    public Guid ClientRequestId { get; set; }
    public string Operation { get; set; } = string.Empty;
    public Guid TargetId { get; set; }
    public string IntentHash { get; set; } = string.Empty;
    public short FirstStatusCode { get; set; }
    public long? AppliedVersion { get; set; }
    public string? InlineReportsJson { get; set; }
}
