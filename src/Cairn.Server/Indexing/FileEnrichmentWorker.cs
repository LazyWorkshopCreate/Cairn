using System.Text;
using Cairn.Server.Data;
using Cairn.Server.Diagnostics;
using Cairn.Server.Files;
using Cairn.Server.Hosting;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Indexing;

/// <summary>
/// Slow Lane worker for documents: runs DeepSeek summary/tag generation and deep security review
/// behind DeepSeekRateGate. LLM failures, 429 cooldowns, or PolicyVersion upgrades never delete lexical
/// chunks or clear previously generated safe summaries/tags.
/// </summary>
public sealed class FileEnrichmentWorker(
    IServiceScopeFactory scopes,
    LocalIndexWakeupBus wakeupBus,
    IConfiguration configuration,
    ILogger<FileEnrichmentWorker> logger,
    TimeProvider clock,
    WriteFreeze freeze,
    DeepSeekRateGate? rateGate = null,
    ISearchTokenizer? tokenizer = null) : BackgroundService
{
    public const int DefaultMaxConcurrency = 1;
    public const int MinConcurrency = 1;
    public const int MaxAllowedConcurrency = 4;

    internal static int ResolveMaxConcurrency(IConfiguration configuration) =>
        Math.Clamp(
            configuration.GetValue("Indexing:FileEnrichmentConcurrency", DefaultMaxConcurrency),
            MinConcurrency,
            MaxAllowedConcurrency);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        ConcurrentWorkerLoop.RunAsync(
            nameof(FileEnrichmentWorker),
            IndexWakeupLane.FileSlow,
            ResolveMaxConcurrency(configuration),
            MinConcurrency,
            MaxAllowedConcurrency,
            ConcurrentWorkerLoop.DefaultFallbackPollDelay,
            scopes,
            wakeupBus,
            freeze,
            logger,
            clock,
            TryClaimAsync,
            ExecuteClaimedAsync,
            () => rateGate?.GetCooldownRemaining(),
            stoppingToken);

    public async Task<bool> ProcessOnceAsync(CancellationToken cancellationToken)
    {
        if (rateGate?.GetCooldownRemaining() is { } cooldown && cooldown > TimeSpan.Zero)
            return false;

        return await ConcurrentWorkerLoop.RunOnceAsync(
            scopes,
            freeze,
            TryClaimAsync,
            ExecuteClaimedAsync,
            cancellationToken);
    }

    private sealed record ClaimedFileEnrichmentJob(
        FileSearchProjection Job,
        Guid LeaseId,
        int NextAttempt,
        DateTimeOffset StartedAt);

    private async Task<ClaimedFileEnrichmentJob?> TryClaimAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        if (rateGate?.GetCooldownRemaining() is { } cooldown && cooldown > TimeSpan.Zero)
            return null;

        var db = services.GetRequiredService<CairnDbContext>();
        var config = services.GetRequiredService<IConfiguration>();
        var searchDocs = services.GetService<SearchDocumentWriter>()
            ?? new SearchDocumentWriter(db, tokenizer ?? CjkBigramSearchTokenizer.Default);
        var maxAttempts = IndexWorkerPolicy.GetMaxAttempts(config);
        var now = clock.GetUtcNow();
        await IndexRunRecorder.ExpireAsync(db, "file", now, cancellationToken);
        var policyVersion = DeepSeekSummaryClient.PolicyVersion;

        // Exhausted enrichment attempts stop retrying while keeping chunks and any prior safe metadata intact.
        // Never stamp current PolicyVersion without a verified current deterministic scan.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE file_search_projections
            SET "EnrichmentState" = 2, "EnrichmentLeaseId" = NULL, "EnrichmentLeaseUntil" = NULL,
                "EnrichmentErrorCode" = coalesce("EnrichmentErrorCode", 'index_retry_limit'),
                "State" = 2, "LeaseId" = NULL, "LeaseUntil" = NULL,
                "PolicyVersion" = CASE
                    WHEN "LexicalRevisionId" = "TargetRevisionId" AND "SecurityScannedAt" IS NOT NULL
                    THEN {policyVersion}
                    ELSE "PolicyVersion"
                END,
                "LastErrorCode" = coalesce("LastErrorCode", 'index_retry_limit'),
                "NeedsBackfill" = false, "UpdatedAt" = {now}
            WHERE "LexicalState" = 2
                AND "LexicalRevisionId" = "TargetRevisionId"
                AND "LexicalPolicyVersion" = {policyVersion}
                AND ("SecurityScannedAt" IS NOT NULL OR "LexicalErrorCode" IS NULL)
                AND "EnrichmentState" IN (0, 1)
                AND ("EnrichmentState" = 0 OR "EnrichmentLeaseUntil" <= {now})
                AND "EnrichmentAttempts" >= {maxAttempts}
            """, cancellationToken);

        var leaseId = Guid.NewGuid();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var job = (await db.FileSearchProjections.FromSqlInterpolated($"""
            SELECT * FROM file_search_projections
            WHERE "LexicalState" = 2
                AND "LexicalRevisionId" = "TargetRevisionId"
                AND "LexicalPolicyVersion" = {policyVersion}
                AND ("SecurityScannedAt" IS NOT NULL OR "LexicalErrorCode" IS NULL)
                AND "EnrichmentState" IN (0, 1)
                AND (("EnrichmentState" = 0 AND "EnrichmentNextAttemptAt" <= {now})
                    OR ("EnrichmentState" = 1 AND "EnrichmentLeaseUntil" <= {now}))
                AND "EnrichmentAttempts" < {maxAttempts}
            ORDER BY "EnrichmentNextAttemptAt", "UpdatedAt"
            LIMIT 1 FOR UPDATE SKIP LOCKED
            """).AsNoTracking().ToListAsync(cancellationToken)).FirstOrDefault();

        if (job is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        var nextAttempt = job.EnrichmentAttempts + 1;
        await db.FileSearchProjections.Where(x => x.FileNodeId == job.FileNodeId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.EnrichmentState, EnrichmentState.Leased)
                .SetProperty(x => x.EnrichmentLeaseId, leaseId)
                .SetProperty(x => x.EnrichmentLeaseUntil, now.AddMinutes(2))
                .SetProperty(x => x.EnrichmentAttempts, nextAttempt)
                .SetProperty(x => x.State, FileIndexState.Leased)
                .SetProperty(x => x.LeaseId, leaseId)
                .SetProperty(x => x.LeaseUntil, now.AddMinutes(2))
                .SetProperty(x => x.Attempts, nextAttempt)
                .SetProperty(x => x.UpdatedAt, now), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new ClaimedFileEnrichmentJob(job, leaseId, nextAttempt, now);
    }

    private async Task ExecuteClaimedAsync(
        IServiceProvider services,
        ClaimedFileEnrichmentJob claimed,
        CancellationToken cancellationToken)
    {
        var job = claimed.Job;
        var leaseId = claimed.LeaseId;
        var nextAttempt = claimed.NextAttempt;
        var startedAt = claimed.StartedAt;

        var db = services.GetRequiredService<CairnDbContext>();
        var config = services.GetRequiredService<IConfiguration>();
        var searchDocs = services.GetService<SearchDocumentWriter>()
            ?? new SearchDocumentWriter(db, tokenizer ?? CjkBigramSearchTokenizer.Default);
        var maxAttempts = IndexWorkerPolicy.GetMaxAttempts(config);
        var policyVersion = DeepSeekSummaryClient.PolicyVersion;

        var run = await IndexRunRecorder.StartAsync(db, "file", job.FileNodeId,
            job.TargetRevisionId, nextAttempt, startedAt, cancellationToken);
        Task Finish(IndexRunOutcome outcome, string? errorCode = null, string? model = null,
            TokenUsage? usage = null, ContentSecurityAssessment? security = null) =>
            IndexRunRecorder.FinishAsync(db, run, outcome, clock.GetUtcNow(), model, usage, errorCode, cancellationToken, security);

        using var admission = Vault.SummaryAdmission.For(services, false, job.FileNodeId, job.TargetRevisionId, leaseId);
        var modelAttempted = false;
        var currentDeterministicScanComplete = job.LexicalRevisionId == job.TargetRevisionId
            && job.LexicalPolicyVersion == policyVersion
            && job.SecurityScannedAt is not null;
        ContentSecurityAssessment? scanWithoutModel = null;
        try
        {
            var node = await db.FileNodes.AsNoTracking().SingleOrDefaultAsync(x =>
                x.Id == job.FileNodeId && x.DeletedAt == null && x.CurrentRevisionId == job.TargetRevisionId,
                cancellationToken);
            if (node is null)
            {
                await db.FileSearchProjections.Where(x => x.FileNodeId == job.FileNodeId
                        && x.TargetRevisionId == job.TargetRevisionId && x.EnrichmentLeaseId == leaseId)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.EnrichmentState, EnrichmentState.Skipped)
                        .SetProperty(x => x.EnrichmentLeaseId, (Guid?)null)
                        .SetProperty(x => x.EnrichmentLeaseUntil, (DateTimeOffset?)null)
                        .SetProperty(x => x.EnrichmentErrorCode, "stale_file")
                        .SetProperty(x => x.State, FileIndexState.Complete)
                        .SetProperty(x => x.LeaseId, (Guid?)null)
                        .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                        .SetProperty(x => x.PolicyVersion, policyVersion)
                        .SetProperty(x => x.LastErrorCode, "stale_file")
                        .SetProperty(x => x.UpdatedAt, clock.GetUtcNow()), cancellationToken);
                await Finish(IndexRunOutcome.Skipped, "stale_file");
                return;
            }

            var jobRow = db.FileSearchProjections.Where(x => x.FileNodeId == job.FileNodeId
                && x.TargetRevisionId == job.TargetRevisionId && x.EnrichmentLeaseId == leaseId);

            if (!await Vault.SummaryAdmission.EligibleAsync(services, job.FileNodeId, job.TargetRevisionId, cancellationToken))
            {
                await services.GetRequiredService<ModelCallAttemptRecorder>().SkipAsync(
                    ModelCallContext.ForIndexRun(run.Id), "deepseek",
                    DeepSeekSummaryClient.RequestedModel, "model_not_configured", cancellationToken);
                var skippedAt = clock.GetUtcNow();
                var hasCurrentScan = job.LexicalRevisionId == job.TargetRevisionId && job.SecurityScannedAt is not null;
                var skipped = await jobRow.ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.EnrichmentState, EnrichmentState.Skipped)
                    .SetProperty(x => x.EnrichmentLeaseId, (Guid?)null)
                    .SetProperty(x => x.EnrichmentLeaseUntil, (DateTimeOffset?)null)
                    .SetProperty(x => x.EnrichmentErrorCode, "model_not_configured")
                    .SetProperty(x => x.State, FileIndexState.Complete)
                    .SetProperty(x => x.LeaseId, (Guid?)null)
                    .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                    .SetProperty(x => x.PolicyVersion, hasCurrentScan ? policyVersion : job.PolicyVersion)
                    .SetProperty(x => x.LastErrorCode, "model_not_configured")
                    .SetProperty(x => x.UpdatedAt, skippedAt), cancellationToken);
                await Finish(skipped == 1 ? IndexRunOutcome.Skipped : IndexRunOutcome.Superseded,
                    skipped == 1 ? "model_not_configured" : null);
                return;
            }

            var revision = await db.FileRevisions.AsNoTracking().SingleAsync(x =>
                x.Id == job.TargetRevisionId && x.FileNodeId == node.Id, cancellationToken);
            var bytes = await services.GetRequiredService<IImmutableBlobStore>()
                .ReadAsync(revision.BlobKey, cancellationToken);
            var rawSource = new UTF8Encoding(false, true).GetString(bytes);
            var rawScan = ContentSecurityScanner.ScanRaw(rawSource, node.Kind, isSite: false);
            currentDeterministicScanComplete = rawScan.IsComplete;
            var text = job.ExtractedText ?? MarkdownHtmlParser.Parse(rawSource, node.Kind).ExtractedText;

            var deterministic = rawScan.ToDeterministicAssessment();
            var security = IndexWorkerPolicy.RetainKnownHighRisk(deterministic,
                job.SecurityRiskLevel, job.SecurityCategories, job.SecurityFindingsJson);
            scanWithoutModel = security;

            if (!rawScan.IsComplete || string.IsNullOrWhiteSpace(text))
            {
                var skipCode = !rawScan.IsComplete ? "security_scan_incomplete"
                    : security.IsHighRisk ? null : "empty_text";
                var doneAt = clock.GetUtcNow();
                var completedScan = !rawScan.IsComplete ? (DateTimeOffset?)null : doneAt;
                await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
                await FileSearchChunkMaintenance.LockWorkspaceAsync(db, node.WorkspaceId, cancellationToken);
                var updated = await jobRow.ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.EnrichmentState, EnrichmentState.Skipped)
                    .SetProperty(x => x.EnrichmentLeaseId, (Guid?)null)
                    .SetProperty(x => x.EnrichmentLeaseUntil, (DateTimeOffset?)null)
                    .SetProperty(x => x.EnrichmentErrorCode, skipCode)
                    .SetProperty(x => x.SecurityScannedAt, completedScan)
                    .SetProperty(x => x.State, FileIndexState.Complete)
                    .SetProperty(x => x.LeaseId, (Guid?)null)
                    .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                    .SetProperty(x => x.PolicyVersion, policyVersion)
                    .SetProperty(x => x.LastErrorCode, skipCode)
                    .SetProperty(x => x.UpdatedAt, doneAt), cancellationToken);
                if (updated == 1 && !rawScan.IsComplete)
                {
                    await FileSearchChunkMaintenance.DeleteFileAsync(db, node.Id, cancellationToken);
                    await searchDocs.RefreshFileLexicalAsync(
                        node.Id, job.TargetRevisionId, extractedText: null,
                        securityRiskLevel: security.RiskLevel, lexicalChunksVerified: false, cancellationToken);
                }
                await tx.CommitAsync(cancellationToken);
                await Finish(!rawScan.IsComplete ? IndexRunOutcome.Failed : IndexRunOutcome.Skipped, skipCode, security: security);
                return;
            }

            if (admission?.Managed == true && (security.IsHighRisk || rawScan.HasSignals || !rawScan.IsComplete))
                throw new Vault.SummaryDenied();
            modelAttempted = true;
            var metadata = await services.GetRequiredService<DeepSeekSummaryClient>()
                .GenerateAsync(text, ModelCallContext.ForIndexRun(run.Id), cancellationToken, rawScan,
                    requireExplicitClearance: job.SecurityRiskLevel == ContentSecurityScanner.RiskHigh || rawScan.HasSignals, admission: admission);
            var modelSecurity = metadata.Security.IsHighRisk
                ? IndexWorkerPolicy.RetainKnownHighRisk(metadata.Security, job.SecurityRiskLevel,
                    job.SecurityCategories, job.SecurityFindingsJson)
                : metadata.Security;
            var modelTags = ContentSecurityScanner.ApplySecurityTags(metadata.Tags, modelSecurity);
            var completedAt = clock.GetUtcNow();

            var completed = 0;
            await using (var tx = await db.Database.BeginTransactionAsync(cancellationToken))
            {
                await FileSearchChunkMaintenance.LockWorkspaceAsync(db, node.WorkspaceId, cancellationToken);
                var currentNode = await db.FileNodes.AsNoTracking().SingleOrDefaultAsync(item => item.Id == job.FileNodeId
                    && item.DeletedAt == null && item.CurrentRevisionId == job.TargetRevisionId, cancellationToken);
                if (currentNode is null || currentNode.WorkspaceId != node.WorkspaceId)
                {
                    await db.FileSearchProjections.Where(row => row.FileNodeId == job.FileNodeId
                            && row.TargetRevisionId == job.TargetRevisionId && row.EnrichmentLeaseId == leaseId)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(row => row.EnrichmentState, EnrichmentState.Skipped)
                            .SetProperty(row => row.EnrichmentLeaseId, (Guid?)null)
                            .SetProperty(row => row.EnrichmentLeaseUntil, (DateTimeOffset?)null)
                            .SetProperty(row => row.EnrichmentErrorCode, "stale_file")
                            .SetProperty(row => row.State, FileIndexState.Complete)
                            .SetProperty(row => row.LeaseId, (Guid?)null)
                            .SetProperty(row => row.LeaseUntil, (DateTimeOffset?)null)
                            .SetProperty(row => row.PolicyVersion, policyVersion)
                            .SetProperty(row => row.LastErrorCode, "stale_file")
                            .SetProperty(row => row.UpdatedAt, completedAt), cancellationToken);
                    if (admission != null) await admission.BeforeCommitAsync(cancellationToken);
                    await tx.CommitAsync(cancellationToken);
                    await Finish(IndexRunOutcome.Skipped, "stale_file", metadata.Model, metadata.Usage, modelSecurity);
                    return;
                }

                completed = await jobRow.ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.GeneratedRevisionId, job.TargetRevisionId)
                    .SetProperty(x => x.Summary, metadata.Summary)
                    .SetProperty(x => x.Tags, modelTags)
                    .SetProperty(x => x.Model, metadata.Model)
                    .SetProperty(x => x.SystemFingerprint, metadata.SystemFingerprint)
                    .SetProperty(x => x.PolicyVersion, metadata.PolicyVersion)
                    .SetProperty(x => x.SecurityRiskLevel, modelSecurity.RiskLevel)
                    .SetProperty(x => x.SecurityCategories, modelSecurity.Categories.ToArray())
                    .SetProperty(x => x.SecurityFindingsJson, modelSecurity.SerializeFindingsJson())
                    .SetProperty(x => x.SecurityScannedAt, completedAt)
                    .SetProperty(x => x.EnrichmentState, EnrichmentState.Complete)
                    .SetProperty(x => x.EnrichmentLeaseId, (Guid?)null)
                    .SetProperty(x => x.EnrichmentLeaseUntil, (DateTimeOffset?)null)
                    .SetProperty(x => x.EnrichmentErrorCode, (string?)null)
                    .SetProperty(x => x.State, FileIndexState.Complete)
                    .SetProperty(x => x.LeaseId, (Guid?)null)
                    .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                    .SetProperty(x => x.LastErrorCode, (string?)null)
                    .SetProperty(x => x.UpdatedAt, completedAt), cancellationToken);
                if (completed == 1)
                {
                    if (modelSecurity.IsHighRisk)
                    {
                        await FileSearchChunkMaintenance.DeleteFileAsync(db, currentNode.Id, cancellationToken);
                    }
                    else if (!await db.FileSearchChunks.AnyAsync(c => c.FileNodeId == currentNode.Id && c.RevisionId == job.TargetRevisionId, cancellationToken))
                    {
                        var count = await FileSearchChunkMaintenance.ReplaceAsync(db, currentNode, job.TargetRevisionId,
                            rawSource, completedAt, cancellationToken, tokenizer);
                        if (count == 0)
                            await db.FileSearchProjections.Where(r => r.FileNodeId == job.FileNodeId && r.TargetRevisionId == job.TargetRevisionId)
                                .ExecuteUpdateAsync(s => s.SetProperty(r => r.LastErrorCode, FileSearchChunkMaintenance.NoChunksErrorCode), cancellationToken);
                    }
                    await FileLexicalIndexWorker.StampRevisionSecurityAsync(db, job.TargetRevisionId, modelSecurity,
                        completedAt, metadata.PolicyVersion, cancellationToken);
                    await searchDocs.RefreshFileEnrichmentAsync(
                        currentNode.Id,
                        job.TargetRevisionId,
                        modelSecurity.IsHighRisk ? null : metadata.Summary,
                        modelTags,
                        modelSecurity.RiskLevel,
                        cancellationToken);
                    if (admission != null) await admission.BeforeCommitAsync(cancellationToken);
                }
                await tx.CommitAsync(cancellationToken);
            }

            if (completed == 1 && admission != null) await admission.CompleteAsync(cancellationToken);
            await Finish(completed == 1 ? IndexRunOutcome.Succeeded : IndexRunOutcome.Superseded,
                model: metadata.Model, usage: metadata.Usage, security: modelSecurity);
            if (completed == 1 && modelSecurity.IsHighRisk
                && (!deterministic.IsHighRisk || modelSecurity.Findings.Any(finding => finding.Source != "rule")))
            {
                logger.LogWarning(
                    "High-risk content detected in file {NodeId} ({FileName}): categories={Categories}, findings={Count}",
                    node.Id, node.Name, string.Join(",", modelSecurity.Categories), modelSecurity.Findings.Count);
                await FileIndexWorker.RecordSecurityAlertAsync(services, "file", node.Id, node.Name, run.Id, completedAt, modelSecurity);
            }
        }
        catch (Vault.SummaryDenied denied)
        {
            if (!denied.Late)
                await db.FileSearchProjections.Where(x => x.FileNodeId == job.FileNodeId
                    && x.TargetRevisionId == job.TargetRevisionId && x.EnrichmentLeaseId == leaseId)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.EnrichmentState, EnrichmentState.Skipped)
                        .SetProperty(x => x.EnrichmentLeaseId, (Guid?)null)
                        .SetProperty(x => x.EnrichmentLeaseUntil, (DateTimeOffset?)null)
                        .SetProperty(x => x.State, FileIndexState.Complete)
                        .SetProperty(x => x.LeaseId, (Guid?)null)
                        .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                        .SetProperty(x => x.EnrichmentErrorCode, "model_not_configured"), cancellationToken);
            await Finish(IndexRunOutcome.Skipped, "model_not_configured");
        }
        catch (DeepSeekRateDeferredException deferred)
        {
            var deferredAt = clock.GetUtcNow();
            var retryAt = deferredAt.Add(deferred.RetryAfter);
            await db.FileSearchProjections.Where(x => x.FileNodeId == job.FileNodeId
                    && x.TargetRevisionId == job.TargetRevisionId && x.EnrichmentLeaseId == leaseId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.EnrichmentState, EnrichmentState.Pending)
                    .SetProperty(x => x.EnrichmentLeaseId, (Guid?)null)
                    .SetProperty(x => x.EnrichmentLeaseUntil, (DateTimeOffset?)null)
                    .SetProperty(x => x.EnrichmentAttempts, Math.Max(0, nextAttempt - 1))
                    .SetProperty(x => x.EnrichmentNextAttemptAt, retryAt)
                    .SetProperty(x => x.State, FileIndexState.Pending)
                    .SetProperty(x => x.LeaseId, (Guid?)null)
                    .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                    .SetProperty(x => x.Attempts, Math.Max(0, nextAttempt - 1))
                    .SetProperty(x => x.NextAttemptAt, retryAt)
                    .SetProperty(x => x.UpdatedAt, deferredAt), cancellationToken);
            await Finish(IndexRunOutcome.Skipped, "model_rate_deferred", security: scanWithoutModel);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            var errorCode = IndexWorkerPolicy.ClassifyError(exception);
            var dsException = exception as DeepSeekSummaryException;
            logger.LogWarning(
                "File enrichment attempt {Attempt}/{MaxAttempts} failed for {NodeId}: {ErrorCode} ({Reason})",
                nextAttempt, maxAttempts, job.FileNodeId, errorCode, exception.Message);
            var delaySeconds = IndexWorkerPolicy.RetryDelaySeconds(nextAttempt);
            var failedAt = clock.GetUtcNow();
            var retryAt = failedAt.AddSeconds(delaySeconds);
            if (errorCode == "model_rate_limited" && rateGate?.CooldownUntil is { } cooldownUntil && cooldownUntil > retryAt)
                retryAt = cooldownUntil;

            var exhausted = nextAttempt >= maxAttempts;
            var clearOnMissingBlob = exhausted && errorCode == "blob_missing";
            var isHighRisk = scanWithoutModel?.IsHighRisk == true || job.SecurityRiskLevel == ContentSecurityScanner.RiskHigh;
            var riskTags = scanWithoutModel is { IsHighRisk: true } assessment
                ? ContentSecurityScanner.ApplySecurityTags([], assessment)
                : job.SecurityRiskLevel == ContentSecurityScanner.RiskHigh
                    ? job.Tags.Where(ContentSecurityScanner.IsHighRiskTag).ToArray()
                    : Array.Empty<string>();

            // Never delete existing lexical chunks or wipe prior safe summary/tags on LLM failure / 429 / PolicyVersion upgrade.
            // Never stamp current PolicyVersion without a verified current deterministic scan.
            await db.FileSearchProjections.Where(x => x.FileNodeId == job.FileNodeId
                    && x.TargetRevisionId == job.TargetRevisionId && x.EnrichmentLeaseId == leaseId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.EnrichmentState, exhausted ? EnrichmentState.Complete : EnrichmentState.Pending)
                    .SetProperty(x => x.EnrichmentLeaseId, (Guid?)null)
                    .SetProperty(x => x.EnrichmentLeaseUntil, (DateTimeOffset?)null)
                    .SetProperty(x => x.EnrichmentNextAttemptAt, retryAt)
                    .SetProperty(x => x.EnrichmentErrorCode, errorCode)
                    .SetProperty(x => x.State, exhausted ? FileIndexState.Complete : FileIndexState.Pending)
                    .SetProperty(x => x.LeaseId, (Guid?)null)
                    .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                    // Never stamp current PolicyVersion when retaining an old-policy summary on exhaustion;
                    // LexicalPolicyVersion already tracks the verified deterministic scan policy.
                    .SetProperty(x => x.PolicyVersion,
                        exhausted && currentDeterministicScanComplete && !clearOnMissingBlob
                            && (isHighRisk || job.Summary is null || job.PolicyVersion is null)
                            ? policyVersion
                            : job.PolicyVersion)
                    .SetProperty(x => x.SecurityScannedAt, x => clearOnMissingBlob ? null : x.SecurityScannedAt)
                    .SetProperty(x => x.GeneratedRevisionId, x => clearOnMissingBlob || isHighRisk ? null : x.GeneratedRevisionId)
                    .SetProperty(x => x.Summary, x => clearOnMissingBlob || isHighRisk ? null : x.Summary)
                    .SetProperty(x => x.Model, x => clearOnMissingBlob || isHighRisk ? null : x.Model)
                    .SetProperty(x => x.SystemFingerprint, x => clearOnMissingBlob || isHighRisk ? null : x.SystemFingerprint)
                    .SetProperty(x => x.Tags, x => clearOnMissingBlob || isHighRisk ? riskTags : x.Tags)
                    .SetProperty(x => x.NextAttemptAt, retryAt)
                    .SetProperty(x => x.LastErrorCode, errorCode)
                    .SetProperty(x => x.UpdatedAt, failedAt), cancellationToken);
            await Finish(IndexRunOutcome.Failed, errorCode,
                modelAttempted ? DeepSeekSummaryClient.RequestedModel : null,
                dsException?.Usage, scanWithoutModel);
            await FileIndexWorker.RecordDiagnosticAsync(services, "file_enrichment_worker", "file", job.FileNodeId,
                run.Id, nextAttempt, maxAttempts, exhausted, startedAt, failedAt, errorCode, exception);
        }
    }
}
