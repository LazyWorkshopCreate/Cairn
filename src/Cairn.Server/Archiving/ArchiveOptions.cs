using Cairn.Server.Diagnostics;

namespace Cairn.Server.Archiving;

public static class LogStreamNames
{
    public const string AuditEvents = "audit_events";
    public const string IndexRuns = "index_runs";
    public const string DiagnosticLogs = "diagnostic_logs";
    public const string ModelCallAttempts = "model_call_attempts";

    public static readonly string[] All = [AuditEvents, DiagnosticLogs, ModelCallAttempts, IndexRuns];

    public static bool IsValid(string? stream) =>
        stream is AuditEvents or IndexRuns or DiagnosticLogs or ModelCallAttempts;

    public static string Label(string stream) => stream switch
    {
        AuditEvents => "审计记录",
        IndexRuns => "索引记录",
        DiagnosticLogs => "诊断日志",
        ModelCallAttempts => "模型调用日志",
        _ => stream
    };

    public static LogRetentionPolicy DefaultPolicy(string stream, DateTimeOffset now) => stream switch
    {
        AuditEvents => new LogRetentionPolicy
        {
            Stream = AuditEvents,
            Enabled = true,
            HotRetentionDays = 90,
            ArchiveRetentionDays = 365,
            ScheduleHourShanghai = 3,
            MaxActiveLogFileMb = 20,
            UpdatedAt = now
        },
        IndexRuns => new LogRetentionPolicy
        {
            Stream = IndexRuns,
            Enabled = true,
            HotRetentionDays = 30,
            ArchiveRetentionDays = 180,
            ScheduleHourShanghai = 3,
            MaxActiveLogFileMb = 20,
            UpdatedAt = now
        },
        DiagnosticLogs => new LogRetentionPolicy
        {
            Stream = DiagnosticLogs,
            Enabled = true,
            HotRetentionDays = 30,
            ArchiveRetentionDays = 90,
            ScheduleHourShanghai = 3,
            MaxActiveLogFileMb = 20,
            UpdatedAt = now
        },
        ModelCallAttempts => new LogRetentionPolicy
        {
            Stream = ModelCallAttempts,
            Enabled = true,
            HotRetentionDays = 30,
            ArchiveRetentionDays = 180,
            ScheduleHourShanghai = 3,
            MaxActiveLogFileMb = 64,
            UpdatedAt = now
        },
        _ => throw new ArgumentOutOfRangeException(nameof(stream), stream, "Unsupported log stream.")
    };
}

public sealed class ArchiveOptions
{
    public const string Section = "Archive";

    public string? RootPath { get; set; }
    public long MinFreeDiskBytes { get; set; } = 512L * 1024 * 1024;
    public int BatchSize { get; set; } = 2000;
    public int DeleteChunkSize { get; set; } = 1000;
    public int MaxBatchesPerRun { get; set; } = 50;
    public bool WorkerEnabled { get; set; } = true;
    public int PollIntervalMinutes { get; set; } = 30;

    public static string ResolveArchiveRoot(IConfiguration configuration, ArchiveOptions? options = null)
    {
        var configured = options?.RootPath ?? configuration["Archive:RootPath"];
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.GetFullPath(configured);
        var blobRoot = configuration["Blob:RootPath"];
        if (!string.IsNullOrWhiteSpace(blobRoot))
            return Path.GetFullPath(Path.Combine(blobRoot, "archives"));
        return Path.GetFullPath(Path.Combine(Path.GetTempPath(), "cairn-archives"));
    }
}
