using Cairn.Server.Data;
using Cairn.Server.Diagnostics;
using Cairn.Server.Hosting;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Indexing;

/// <summary>
/// Thin compatibility facade for direct single-step document indexing in tests and maintenance tools.
/// Hosted background execution runs on the decoupled <see cref="FileLexicalIndexWorker"/> (Fast Lane)
/// and <see cref="FileEnrichmentWorker"/> (Slow Lane).
/// </summary>
public sealed class FileIndexWorker(
    IServiceScopeFactory scopes,
    LocalIndexWakeupBus wakeupBus,
    ILogger<FileIndexWorker> logger,
    TimeProvider clock,
    WriteFreeze freeze) : BackgroundService
{
    private FileLexicalIndexWorker ResolveLexical(IServiceProvider services)
    {
        _ = logger;
        return new FileLexicalIndexWorker(
            scopes,
            wakeupBus,
            services.GetRequiredService<IConfiguration>(),
            services.GetRequiredService<ILogger<FileLexicalIndexWorker>>(),
            clock,
            freeze);
    }

    private FileEnrichmentWorker ResolveEnrichment(IServiceProvider services) =>
        new(
            scopes,
            wakeupBus,
            services.GetRequiredService<IConfiguration>(),
            services.GetRequiredService<ILogger<FileEnrichmentWorker>>(),
            clock,
            freeze,
            services.GetService<DeepSeekRateGate>());

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var lexical = ResolveLexical(scope.ServiceProvider);
        var enrichment = ResolveEnrichment(scope.ServiceProvider);
        await Task.WhenAll(lexical.StartAsync(stoppingToken), enrichment.StartAsync(stoppingToken));
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            await Task.WhenAll(lexical.StopAsync(CancellationToken.None), enrichment.StopAsync(CancellationToken.None));
        }
    }

    public async Task<bool> ProcessOnceAsync(CancellationToken cancellationToken)
    {
        FileLexicalIndexWorker lexical;
        FileEnrichmentWorker enrichment;
        using (var gateCheck = freeze.TryEnter())
        {
            if (gateCheck is null)
                return false;

            await using var scope = scopes.CreateAsyncScope();
            await SyncLegacyDueRowsAsync(scope.ServiceProvider, clock.GetUtcNow(), cancellationToken);
            lexical = ResolveLexical(scope.ServiceProvider);
            enrichment = ResolveEnrichment(scope.ServiceProvider);
        }

        var lexicalWorked = await lexical.ProcessOnceAsync(cancellationToken);
        var enrichmentWorked = await enrichment.ProcessOnceAsync(cancellationToken);
        return lexicalWorked || enrichmentWorked;
    }

    private static async Task SyncLegacyDueRowsAsync(IServiceProvider services, DateTimeOffset now, CancellationToken ct)
    {
        var db = services.GetRequiredService<CairnDbContext>();
        var policyVersion = DeepSeekSummaryClient.PolicyVersion;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE file_search_projections
            SET "LexicalNextAttemptAt" = CASE
                    WHEN "LexicalState" = 0 AND "State" = 0 AND "NextAttemptAt" <= {now} AND "LexicalNextAttemptAt" > "NextAttemptAt"
                    THEN "NextAttemptAt"
                    ELSE "LexicalNextAttemptAt"
                END,
                "EnrichmentNextAttemptAt" = CASE
                    WHEN "EnrichmentState" = 0 AND "State" = 0 AND "NextAttemptAt" <= {now} AND "EnrichmentNextAttemptAt" > "NextAttemptAt"
                    THEN "NextAttemptAt"
                    ELSE "EnrichmentNextAttemptAt"
                END,
                "LexicalState" = CASE
                    WHEN "State" = 2 AND "LexicalState" = 0 AND "IndexedRevisionId" = "TargetRevisionId"
                        AND "NeedsBackfill" = true AND "PolicyVersion" = {policyVersion}
                    THEN 2
                    ELSE "LexicalState"
                END,
                "LexicalPolicyVersion" = CASE
                    WHEN "State" = 2 AND "LexicalState" = 0 AND "IndexedRevisionId" = "TargetRevisionId"
                        AND "NeedsBackfill" = true AND "PolicyVersion" = {policyVersion}
                        AND "SecurityScannedAt" IS NOT NULL
                    THEN {policyVersion}
                    ELSE "LexicalPolicyVersion"
                END,
                "EnrichmentState" = CASE
                    WHEN "State" = 2 AND "EnrichmentState" = 0 AND "IndexedRevisionId" = "TargetRevisionId"
                        AND "NeedsBackfill" = true AND "PolicyVersion" = {policyVersion}
                    THEN 2
                    ELSE "EnrichmentState"
                END
            WHERE ("State" = 0 AND "NextAttemptAt" <= {now}
                    AND (("LexicalState" = 0 AND "LexicalNextAttemptAt" > "NextAttemptAt")
                        OR ("EnrichmentState" = 0 AND "EnrichmentNextAttemptAt" > "NextAttemptAt")))
                OR ("State" = 2 AND ("LexicalState" = 0 OR "EnrichmentState" = 0)
                    AND "IndexedRevisionId" = "TargetRevisionId"
                    AND "NeedsBackfill" = true AND "PolicyVersion" = {policyVersion})
            """, ct);
    }

    internal static async Task RecordDiagnosticAsync(
        IServiceProvider services,
        string workerName,
        string resourceType,
        Guid resourceId,
        Guid runId,
        int attempt,
        int maxAttempts,
        bool exhausted,
        DateTimeOffset startedAt,
        DateTimeOffset failedAt,
        string errorCode,
        Exception exception)
    {
        var diagnostics = services.GetService<DiagnosticLogService>();
        if (diagnostics is null) return;
        var ds = exception as DeepSeekSummaryException;
        var http = exception as HttpRequestException;
        var statusCode = ds?.UpstreamStatusCode ?? (int?)http?.StatusCode ?? 500;
        var summary = $"attempt={attempt}/{maxAttempts}; exhausted={exhausted}; finishReason={ds?.FinishReason ?? "-"}; completionTokens={(ds?.Usage is { } u ? u.CompletionTokens.ToString() : "-")}";
        await diagnostics.RecordAsync(new DiagnosticLog
        {
            OccurredAt = failedAt,
            Severity = exhausted ? "error" : "warning",
            SourceChannel = "worker",
            ClientCommand = workerName,
            AuthMethod = "worker",
            TraceId = runId.ToString("D"),
            HttpMethod = "INDEX",
            Path = $"/internal/indexing/{resourceType}/{resourceId:D}",
            StatusCode = statusCode,
            DurationMs = (int)Math.Clamp((failedAt - startedAt).TotalMilliseconds, 0, int.MaxValue),
            ErrorCode = DiagnosticSanitizer.TruncateChars(errorCode, 100),
            ErrorMessage = DiagnosticSanitizer.TruncateChars(DiagnosticSanitizer.SanitizePlainText(exception.Message, 1000), 1000),
            ResponseBodyExcerpt = summary,
            ExceptionType = DiagnosticSanitizer.TruncateChars(exception.GetType().FullName, 200)
        }, CancellationToken.None);
    }

    internal static async Task RecordSecurityAlertAsync(
        IServiceProvider services,
        string resourceType,
        Guid resourceId,
        string resourceName,
        Guid runId,
        DateTimeOffset scannedAt,
        ContentSecurityAssessment security)
    {
        var diagnostics = services.GetService<DiagnosticLogService>();
        if (diagnostics is null) return;
        var message = $"检测到高危内容（{string.Join(", ", security.Categories)}），共命中 {security.Findings.Count} 项：{resourceName}";
        await diagnostics.RecordAsync(new DiagnosticLog
        {
            OccurredAt = scannedAt,
            Severity = "warning",
            SourceChannel = "worker",
            ClientCommand = "content_security_scan",
            AuthMethod = "worker",
            TraceId = runId.ToString("D"),
            HttpMethod = "SCAN",
            Path = $"/internal/indexing/{resourceType}/{resourceId:D}",
            StatusCode = 422,
            DurationMs = 0,
            ErrorCode = "content_security_high_risk",
            ErrorMessage = DiagnosticSanitizer.TruncateChars(DiagnosticSanitizer.SanitizePlainText(message, 1000), 1000),
            ResponseBodyExcerpt = DiagnosticSanitizer.TruncateChars(security.SerializeFindingsJson(), 2000)
        }, CancellationToken.None);
    }
}
