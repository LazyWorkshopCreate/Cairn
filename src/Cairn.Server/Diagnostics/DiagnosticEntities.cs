namespace Cairn.Server.Diagnostics;

public sealed class DiagnosticLog
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTimeOffset OccurredAt { get; set; }
    public string Severity { get; set; } = "warning";
    public string SourceChannel { get; set; } = "anonymous";
    public string? ClientCommand { get; set; }
    public string? ClientVersion { get; set; }
    public Guid? ActorUserId { get; set; }
    public string AuthMethod { get; set; } = "anonymous";
    public string? ClientId { get; set; }
    public string? RemoteIp { get; set; }
    public string TraceId { get; set; } = string.Empty;
    public string? ClientRequestId { get; set; }
    public string HttpMethod { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string? QueryString { get; set; }
    public int StatusCode { get; set; }
    public int DurationMs { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public string RequestHeadersJson { get; set; } = "{}";
    public string? RequestBodyExcerpt { get; set; }
    public string? ResponseBodyExcerpt { get; set; }
    public string? ExceptionType { get; set; }
    public string? ExceptionStackExcerpt { get; set; }
}

public sealed class LogRetentionPolicy
{
    public string Stream { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public int HotRetentionDays { get; set; }
    public int ArchiveRetentionDays { get; set; }
    public int ScheduleHourShanghai { get; set; } = 3;
    public int MaxActiveLogFileMb { get; set; } = 20;
    public DateTimeOffset UpdatedAt { get; set; }
    public Guid? UpdatedBy { get; set; }
}

public sealed class LogArchiveBatch
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Stream { get; set; } = string.Empty;
    public string TriggerKind { get; set; } = "scheduled";
    public Guid? TriggeredByUserId { get; set; }
    public string Status { get; set; } = "archived";
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset? ExpiredAt { get; set; }
    public DateTimeOffset CutoffAt { get; set; }
    public DateTimeOffset? MinTimestamp { get; set; }
    public DateTimeOffset? MaxTimestamp { get; set; }
    public long RecordCount { get; set; }
    public long RawBytes { get; set; }
    public long CompressedBytes { get; set; }
    public string? Sha256 { get; set; }
    public string? RelativePath { get; set; }
    public string? ErrorMessage { get; set; }
}

/// <summary>
/// Durable per-business-day scheduled archive state for one log stream. A scheduled run is
/// claimed inside the stream advisory lock and is only marked completed once the whole round
/// (archival + expiry + local rotation, including the zero-row no-op case) succeeded, so a
/// partial failure resumes instead of consuming the day (SOL-R1-18).
/// </summary>
public sealed class LogArchiveRunState
{
    public string Stream { get; set; } = string.Empty;
    public DateOnly ScheduledDate { get; set; }
    public string State { get; set; } = "running";
    public Guid AttemptId { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? LastError { get; set; }
}

public sealed class DiagnosticsOptions
{
    public const string Section = "Diagnostics";
    public bool Enabled { get; set; } = true;
    public string? LogDirectory { get; set; }
    public long MaxActiveFileBytes { get; set; } = 20L * 1024 * 1024;
    public int MaxRequestBodyBytes { get; set; } = 8 * 1024;
    public int MaxResponseBodyBytes { get; set; } = 4 * 1024;
    public int MaxStackTraceBytes { get; set; } = 8 * 1024;

    public static string ResolveLogDirectory(IConfiguration configuration, DiagnosticsOptions? options = null)
    {
        var configured = options?.LogDirectory ?? configuration["Diagnostics:LogDirectory"];
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.GetFullPath(configured);
        var blobRoot = configuration["Blob:RootPath"];
        if (!string.IsNullOrWhiteSpace(blobRoot))
            return Path.GetFullPath(Path.Combine(blobRoot, "logs", "diagnostics"));
        return Path.GetFullPath(Path.Combine(Path.GetTempPath(), "cairn-diagnostics"));
    }
}
