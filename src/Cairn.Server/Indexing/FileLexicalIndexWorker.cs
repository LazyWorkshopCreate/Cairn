using System.Text;
using Cairn.Server.Data;
using Cairn.Server.Diagnostics;
using Cairn.Server.Files;
using Cairn.Server.Hosting;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Indexing;

/// <summary>
/// Fast Lane worker for documents: performs single-pass Markdown/HTML parsing, full-text 32k overlapping
/// security scanning, FullContentHash metadata reuse checks, and chunk persistence without calling DeepSeek.
/// </summary>
public sealed class FileLexicalIndexWorker(
    IServiceScopeFactory scopes,
    LocalIndexWakeupBus wakeupBus,
    IConfiguration configuration,
    ILogger<FileLexicalIndexWorker> logger,
    TimeProvider clock,
    WriteFreeze freeze,
    ISearchTokenizer? tokenizer = null) : BackgroundService
{
    public const int DefaultMaxConcurrency = 2;
    public const int MinConcurrency = 1;
    public const int MaxAllowedConcurrency = 8;

    internal Func<string, bool>? SimulateScanTimeoutForTests { get; set; }

    internal static int ResolveMaxConcurrency(IConfiguration configuration) =>
        Math.Clamp(
            configuration.GetValue("Indexing:FileLexicalConcurrency", DefaultMaxConcurrency),
            MinConcurrency,
            MaxAllowedConcurrency);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        ConcurrentWorkerLoop.RunAsync(
            nameof(FileLexicalIndexWorker),
            IndexWakeupLane.FileFast,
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
            getCooldownDelay: null,
            stoppingToken);

    public Task<bool> ProcessOnceAsync(CancellationToken cancellationToken) =>
        ConcurrentWorkerLoop.RunOnceAsync(
            scopes,
            freeze,
            TryClaimAsync,
            ExecuteClaimedAsync,
            cancellationToken);

    private sealed record ClaimedFileLexicalJob(
        FileSearchProjection? Job,
        Guid LeaseId,
        int NextAttempt,
        DateTimeOffset StartedAt,
        bool IsBackfillOnly = false);

    private async Task<ClaimedFileLexicalJob?> TryClaimAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<CairnDbContext>();
        var config = services.GetRequiredService<IConfiguration>();
        var searchDocs = services.GetService<SearchDocumentWriter>()
            ?? new SearchDocumentWriter(db, tokenizer ?? CjkBigramSearchTokenizer.Default);
        var maxAttempts = IndexWorkerPolicy.GetMaxAttempts(config);
        var now = clock.GetUtcNow();
        await IndexRunRecorder.ExpireAsync(db, "file", now, cancellationToken);
        var policyVersion = DeepSeekSummaryClient.PolicyVersion;

        await using (var expireTx = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            // Atomic CTE: acquire projection row locks in UPDATE ... RETURNING first so a concurrent
            // final-attempt worker that commits Complete never loses its chunks to a pre-commit DELETE.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                WITH expired AS (
                    UPDATE file_search_projections
                    SET "LexicalState" = 2, "LexicalLeaseId" = NULL, "LexicalLeaseUntil" = NULL,
                        "LexicalPolicyVersion" = NULL, "SecurityScannedAt" = NULL,
                        "LexicalErrorCode" = coalesce("LexicalErrorCode", 'index_retry_limit'),
                        "EnrichmentState" = CASE WHEN "EnrichmentState" IN (0, 1) THEN 3 ELSE "EnrichmentState" END,
                        "EnrichmentLeaseId" = NULL, "EnrichmentLeaseUntil" = NULL,
                        "State" = 2, "LeaseId" = NULL, "LeaseUntil" = NULL,
                        "LastErrorCode" = coalesce("LastErrorCode", 'index_retry_limit'),
                        "NeedsBackfill" = false, "UpdatedAt" = {now}
                    WHERE "LexicalState" IN (0, 1)
                        AND ("LexicalState" = 0 OR "LexicalLeaseUntil" <= {now})
                        AND "LexicalAttempts" >= {maxAttempts}
                    RETURNING "FileNodeId", "TargetRevisionId"
                )
                DELETE FROM file_search_chunks AS chunk
                USING expired
                WHERE chunk."FileNodeId" = expired."FileNodeId"
                    AND chunk."RevisionId" <> expired."TargetRevisionId"
                """, cancellationToken);
            await expireTx.CommitAsync(cancellationToken);
        }

        FileSearchProjection? job;
        var leaseId = Guid.NewGuid();
        var nextAttempt = 0;

        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            job = (await db.FileSearchProjections.FromSqlInterpolated($"""
                SELECT * FROM file_search_projections
                WHERE "LexicalState" IN (0, 1)
                    AND (("LexicalState" = 0 AND "LexicalNextAttemptAt" <= {now})
                        OR ("LexicalState" = 1 AND "LexicalLeaseUntil" <= {now}))
                    AND "LexicalAttempts" < {maxAttempts}
                ORDER BY "LexicalNextAttemptAt", "UpdatedAt"
                LIMIT 1 FOR UPDATE SKIP LOCKED
                """).AsNoTracking().ToListAsync(cancellationToken)).FirstOrDefault();

            var isOutdatedPolicy = false;
            if (job is null)
            {
                // Route outdated LexicalPolicyVersion projections through Fast Lane (regardless of State/EnrichmentState)
                // so pending/expired enrichment rows across a policy change always run a fresh full-text scan first.
                job = (await db.FileSearchProjections.FromSqlInterpolated($"""
                    SELECT * FROM file_search_projections
                    WHERE "LexicalState" = 2
                        AND ("LexicalPolicyVersion" IS NULL OR "LexicalPolicyVersion" < {policyVersion} OR "LexicalPolicyVersion" > {policyVersion})
                        AND "LexicalErrorCode" IS NULL
                        AND "NextAttemptAt" <= {now}
                        AND ("EnrichmentState" <> 1 OR "EnrichmentLeaseUntil" <= {now})
                    ORDER BY "NextAttemptAt", "UpdatedAt"
                    LIMIT 1 FOR UPDATE SKIP LOCKED
                    """).AsNoTracking().ToListAsync(cancellationToken)).FirstOrDefault();
                isOutdatedPolicy = job is not null;
            }

            if (job is null)
            {
                await transaction.RollbackAsync(cancellationToken);
            }
            else
            {
                nextAttempt = isOutdatedPolicy ? 1 : job.LexicalAttempts + 1;
                await db.FileSearchProjections.Where(x => x.FileNodeId == job.FileNodeId)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.LexicalState, LexicalIndexState.Leased)
                        .SetProperty(x => x.LexicalLeaseId, leaseId)
                        .SetProperty(x => x.LexicalLeaseUntil, now.AddMinutes(2))
                        .SetProperty(x => x.LexicalAttempts, nextAttempt)
                        .SetProperty(x => x.EnrichmentState, x => isOutdatedPolicy ? EnrichmentState.Pending : x.EnrichmentState)
                        .SetProperty(x => x.EnrichmentLeaseId, x => isOutdatedPolicy ? null : x.EnrichmentLeaseId)
                        .SetProperty(x => x.EnrichmentLeaseUntil, x => isOutdatedPolicy ? null : x.EnrichmentLeaseUntil)
                        .SetProperty(x => x.State, FileIndexState.Leased)
                        .SetProperty(x => x.LeaseId, leaseId)
                        .SetProperty(x => x.LeaseUntil, now.AddMinutes(2))
                        .SetProperty(x => x.Attempts, nextAttempt)
                        .SetProperty(x => x.NeedsBackfill, false)
                        .SetProperty(x => x.UpdatedAt, now), cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return new ClaimedFileLexicalJob(job, leaseId, nextAttempt, now);
            }
        }

        if (await BackfillCompleteDocumentAsync(db, cancellationToken))
            return new ClaimedFileLexicalJob(null, Guid.Empty, 0, now, IsBackfillOnly: true);

        return null;
    }

    private async Task ExecuteClaimedAsync(
        IServiceProvider services,
        ClaimedFileLexicalJob claimed,
        CancellationToken cancellationToken)
    {
        if (claimed.IsBackfillOnly || claimed.Job is null)
            return;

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
        var modelConfigured = await Vault.SummaryAdmission.EligibleAsync(services, job.FileNodeId,
            job.TargetRevisionId, cancellationToken);

        var run = await IndexRunRecorder.StartAsync(db, "file", job.FileNodeId,
            job.TargetRevisionId, nextAttempt, startedAt, cancellationToken);
        Task Finish(IndexRunOutcome outcome, string? errorCode = null, ContentSecurityAssessment? security = null) =>
            IndexRunRecorder.FinishAsync(db, run, outcome, clock.GetUtcNow(), model: null, usage: null, errorCode, cancellationToken, security);

        ContentSecurityAssessment? scanWithoutModel = null;
        try
        {
            var node = await db.FileNodes.AsNoTracking().SingleOrDefaultAsync(x =>
                x.Id == job.FileNodeId && x.DeletedAt == null && x.CurrentRevisionId == job.TargetRevisionId,
                cancellationToken);
            if (node is null)
            {
                await using var staleTx = await db.Database.BeginTransactionAsync(cancellationToken);
                var staleWorkspaceId = await db.FileNodes.AsNoTracking()
                    .Where(n => n.Id == job.FileNodeId)
                    .Select(n => (Guid?)n.WorkspaceId)
                    .SingleOrDefaultAsync(cancellationToken);
                if (staleWorkspaceId is Guid staleWsId)
                    await FileSearchChunkMaintenance.LockWorkspaceAsync(db, staleWsId, cancellationToken);
                var released = await db.FileSearchProjections.Where(x => x.FileNodeId == job.FileNodeId
                        && x.TargetRevisionId == job.TargetRevisionId && x.LexicalLeaseId == leaseId)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.LexicalState, LexicalIndexState.Complete)
                        .SetProperty(x => x.LexicalPolicyVersion, (string?)null)
                        .SetProperty(x => x.LexicalLeaseId, (Guid?)null)
                        .SetProperty(x => x.LexicalLeaseUntil, (DateTimeOffset?)null)
                        .SetProperty(x => x.LexicalErrorCode, "stale_file")
                        .SetProperty(x => x.EnrichmentState, EnrichmentState.Skipped)
                        .SetProperty(x => x.State, FileIndexState.Complete)
                        .SetProperty(x => x.LeaseId, (Guid?)null)
                        .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                        .SetProperty(x => x.PolicyVersion, policyVersion)
                        .SetProperty(x => x.LastErrorCode, "stale_file")
                        .SetProperty(x => x.UpdatedAt, clock.GetUtcNow()), cancellationToken);
                if (released == 1)
                {
                    await FileSearchChunkMaintenance.DeleteFileAsync(db, job.FileNodeId, cancellationToken);
                    await searchDocs.DeleteFileNodeAsync(job.FileNodeId, cancellationToken);
                }
                await staleTx.CommitAsync(cancellationToken);
                await Finish(released == 1 ? IndexRunOutcome.Skipped : IndexRunOutcome.Superseded,
                    released == 1 ? "stale_file" : null);
                return;
            }

            var revision = await db.FileRevisions.AsNoTracking().SingleAsync(x =>
                x.Id == job.TargetRevisionId && x.FileNodeId == node.Id, cancellationToken);
            var bytes = await services.GetRequiredService<IImmutableBlobStore>()
                .ReadAsync(revision.BlobKey, cancellationToken);
            var rawSource = new UTF8Encoding(false, true).GetString(bytes);

            var rawScan = SimulateScanTimeoutForTests is null
                ? ContentSecurityScanner.ScanRaw(rawSource, node.Kind, isSite: false)
                : ContentSecurityScanner.ScanRawWithHooks(rawSource, node.Kind, isSite: false,
                    simulateTimeoutForRule: SimulateScanTimeoutForTests);
            var parsed = MarkdownHtmlParser.Parse(rawSource, node.Kind);
            var text = parsed.ExtractedText;
            var fullContentHash = parsed.FullContentHash;
            var empty = string.IsNullOrWhiteSpace(parsed.FullText);

            var jobRow = db.FileSearchProjections.Where(x => x.FileNodeId == job.FileNodeId
                && x.TargetRevisionId == job.TargetRevisionId && x.LexicalLeaseId == leaseId);

            const int StaleCommit = -1;
            async Task<int> CommitIndexAsync(bool storeChunks, ContentSecurityAssessment security, DateTimeOffset? stampedAt,
                string? stampedPolicyVersion, bool stampRevision, Func<CancellationToken, Task<int>> update)
            {
                await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
                await FileSearchChunkMaintenance.LockWorkspaceAsync(db, node.WorkspaceId, cancellationToken);
                var currentNode = await db.FileNodes.AsNoTracking().SingleOrDefaultAsync(item => item.Id == job.FileNodeId
                    && item.DeletedAt == null && item.CurrentRevisionId == job.TargetRevisionId, cancellationToken);
                if (currentNode is null || currentNode.WorkspaceId != node.WorkspaceId)
                {
                    var released = await db.FileSearchProjections.Where(row => row.FileNodeId == job.FileNodeId
                            && row.TargetRevisionId == job.TargetRevisionId && row.LexicalLeaseId == leaseId)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(row => row.LexicalState, LexicalIndexState.Complete)
                            .SetProperty(row => row.LexicalPolicyVersion, (string?)null)
                            .SetProperty(row => row.LexicalLeaseId, (Guid?)null)
                            .SetProperty(row => row.LexicalLeaseUntil, (DateTimeOffset?)null)
                            .SetProperty(row => row.LexicalErrorCode, "stale_file")
                            .SetProperty(row => row.EnrichmentState, EnrichmentState.Skipped)
                            .SetProperty(row => row.State, FileIndexState.Complete)
                            .SetProperty(row => row.LeaseId, (Guid?)null)
                            .SetProperty(row => row.LeaseUntil, (DateTimeOffset?)null)
                            .SetProperty(row => row.PolicyVersion, policyVersion)
                            .SetProperty(row => row.LastErrorCode, "stale_file")
                            .SetProperty(row => row.UpdatedAt, clock.GetUtcNow()), cancellationToken);
                    if (released == 1)
                    {
                        await FileSearchChunkMaintenance.DeleteFileAsync(db, job.FileNodeId, cancellationToken);
                        await searchDocs.DeleteFileNodeAsync(job.FileNodeId, cancellationToken);
                    }
                    await tx.CommitAsync(cancellationToken);
                    return released == 1 ? StaleCommit : 0;
                }
                node = currentNode;
                var changed = await update(cancellationToken);
                var committed = db.FileSearchProjections.Where(row => row.FileNodeId == job.FileNodeId
                    && row.TargetRevisionId == job.TargetRevisionId);
                var store = storeChunks && rawScan.IsComplete && security.RiskLevel == ContentSecurityScanner.RiskNone;
                var chunksVerified = false;
                if (changed == 1 && store)
                {
                    var count = await FileSearchChunkMaintenance.ReplaceAsync(db, node, job.TargetRevisionId,
                        parsed.Chunks, clock.GetUtcNow(), cancellationToken, tokenizer);
                    chunksVerified = count > 0;
                    if (count == 0)
                        await committed.ExecuteUpdateAsync(setters => setters
                            .SetProperty(row => row.LexicalErrorCode, FileSearchChunkMaintenance.NoChunksErrorCode)
                            .SetProperty(row => row.LastErrorCode, FileSearchChunkMaintenance.NoChunksErrorCode), cancellationToken);
                }
                else if (changed == 1)
                    await FileSearchChunkMaintenance.DeleteFileAsync(db, job.FileNodeId, cancellationToken);
                if (changed == 1 && stampRevision)
                    await StampRevisionSecurityAsync(db, job.TargetRevisionId, security, stampedAt, stampedPolicyVersion, cancellationToken);
                if (changed == 1)
                    await searchDocs.RefreshFileLexicalAsync(node.Id, job.TargetRevisionId, text, security.RiskLevel, chunksVerified, cancellationToken);
                await tx.CommitAsync(cancellationToken);
                return changed;
            }

            if (!empty && rawScan.IsComplete && !rawScan.HasSignals && job.IndexedRevisionId != job.TargetRevisionId
                && job.GeneratedRevisionId is not null
                && job.GeneratedRevisionId == job.LexicalRevisionId
                && job.SecurityRiskLevel == ContentSecurityScanner.RiskNone
                && job.PolicyVersion == policyVersion && job.Summary is not null && job.Model is not null
                && IndexChangePolicy.CanReuseGeneratedMetadata(job.ExtractedText, job.FullContentHash, parsed.FullText, fullContentHash))
            {
                var indexedAt = clock.GetUtcNow();
                var reused = await CommitIndexAsync(storeChunks: true, ContentSecurityAssessment.Safe, indexedAt,
                    policyVersion, stampRevision: true, token => jobRow.ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.ExtractedText, text)
                        .SetProperty(x => x.FullContentHash, fullContentHash)
                        .SetProperty(x => x.IndexedRevisionId, job.TargetRevisionId)
                        .SetProperty(x => x.LexicalRevisionId, job.TargetRevisionId)
                        .SetProperty(x => x.LexicalPolicyVersion, policyVersion)
                        .SetProperty(x => x.LexicalState, LexicalIndexState.Complete)
                        .SetProperty(x => x.LexicalLeaseId, (Guid?)null)
                        .SetProperty(x => x.LexicalLeaseUntil, (DateTimeOffset?)null)
                        .SetProperty(x => x.LexicalErrorCode, (string?)null)
                        .SetProperty(x => x.EnrichmentState, EnrichmentState.Complete)
                        .SetProperty(x => x.EnrichmentLeaseId, (Guid?)null)
                        .SetProperty(x => x.EnrichmentLeaseUntil, (DateTimeOffset?)null)
                        .SetProperty(x => x.EnrichmentErrorCode, (string?)null)
                        .SetProperty(x => x.SecurityScannedAt, indexedAt)
                        .SetProperty(x => x.State, FileIndexState.Complete)
                        .SetProperty(x => x.LeaseId, (Guid?)null)
                        .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                        .SetProperty(x => x.LastErrorCode, (string?)null)
                        .SetProperty(x => x.UpdatedAt, indexedAt), token));
                if (reused == StaleCommit)
                {
                    await Finish(IndexRunOutcome.Skipped, "stale_file", security: ContentSecurityAssessment.Safe);
                    return;
                }
                await Finish(reused == 1 ? IndexRunOutcome.Skipped : IndexRunOutcome.Superseded,
                    reused == 1 ? "metadata_reused" : null, security: ContentSecurityAssessment.Safe);
                return;
            }

            var deterministic = rawScan.ToDeterministicAssessment();
            var security = IndexWorkerPolicy.RetainKnownHighRisk(deterministic,
                job.SecurityRiskLevel, job.SecurityCategories, job.SecurityFindingsJson);
            scanWithoutModel = security;
            var scannedAt = clock.GetUtcNow();
            var needsReview = !security.IsHighRisk && rawScan.HasSignals;
            if (services.GetService<Vault.VaultPolicy>()?.Current.Source == "VaultManaged"
                && (security.IsHighRisk || rawScan.HasSignals)) modelConfigured = false;
            var skipped = !rawScan.IsComplete ? "security_scan_incomplete"
                : needsReview && (empty || !modelConfigured) ? "security_scan_unresolved"
                : empty ? (security.IsHighRisk ? null : "empty_text")
                : !modelConfigured ? "model_not_configured"
                : null;

            if (deterministic.IsHighRisk)
                await FileIndexWorker.RecordSecurityAlertAsync(services, "file", node.Id, node.Name, run.Id, scannedAt, security);

            if (empty || skipped is not null)
            {
                if (skipped == "model_not_configured")
                {
                    var callContext = ModelCallContext.ForIndexRun(run.Id);
                    await services.GetRequiredService<ModelCallAttemptRecorder>().SkipAsync(callContext, "deepseek",
                        DeepSeekSummaryClient.RequestedModel, skipped, cancellationToken);
                }

                var finalizedAt = clock.GetUtcNow();
                var storeWithoutModel = !empty && skipped == "model_not_configured"
                    && security.RiskLevel == ContentSecurityScanner.RiskNone;
                DateTimeOffset? completedScan = skipped is "security_scan_incomplete" or "security_scan_unresolved"
                    ? null : scannedAt;
                var riskTags = security.IsHighRisk
                    ? ContentSecurityScanner.ApplySecurityTags([], security)
                    : Array.Empty<string>();
                var clearMetadata = security.IsHighRisk || skipped is "security_scan_incomplete" or "security_scan_unresolved";

                var finalized = await CommitIndexAsync(storeWithoutModel, security, completedScan,
                    completedScan is null ? null : policyVersion, stampRevision: true, token => jobRow.ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.ExtractedText, text)
                        .SetProperty(x => x.FullContentHash, fullContentHash)
                        .SetProperty(x => x.IndexedRevisionId, job.TargetRevisionId)
                        .SetProperty(x => x.LexicalRevisionId, job.TargetRevisionId)
                        .SetProperty(x => x.LexicalPolicyVersion, completedScan is null ? null : policyVersion)
                        .SetProperty(x => x.LexicalState, LexicalIndexState.Complete)
                        .SetProperty(x => x.LexicalLeaseId, (Guid?)null)
                        .SetProperty(x => x.LexicalLeaseUntil, (DateTimeOffset?)null)
                        .SetProperty(x => x.LexicalErrorCode, skipped is "security_scan_incomplete" or "security_scan_unresolved" or "empty_text" ? skipped : null)
                        .SetProperty(x => x.EnrichmentState, EnrichmentState.Skipped)
                        .SetProperty(x => x.EnrichmentLeaseId, (Guid?)null)
                        .SetProperty(x => x.EnrichmentLeaseUntil, (DateTimeOffset?)null)
                        .SetProperty(x => x.EnrichmentErrorCode, skipped)
                        .SetProperty(x => x.GeneratedRevisionId, x => clearMetadata ? null : x.GeneratedRevisionId)
                        .SetProperty(x => x.Summary, x => clearMetadata ? null : x.Summary)
                        .SetProperty(x => x.Model, x => clearMetadata ? null : x.Model)
                        .SetProperty(x => x.SystemFingerprint, x => clearMetadata ? null : x.SystemFingerprint)
                        .SetProperty(x => x.Tags, x => clearMetadata ? riskTags : x.Tags)
                        .SetProperty(x => x.SecurityRiskLevel, security.RiskLevel)
                        .SetProperty(x => x.SecurityCategories, security.Categories.ToArray())
                        .SetProperty(x => x.SecurityFindingsJson, security.SerializeFindingsJson())
                        .SetProperty(x => x.SecurityScannedAt, completedScan)
                        .SetProperty(x => x.State, FileIndexState.Complete)
                        .SetProperty(x => x.LeaseId, (Guid?)null)
                        .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                        .SetProperty(x => x.PolicyVersion, policyVersion)
                        .SetProperty(x => x.LastErrorCode, skipped)
                        .SetProperty(x => x.UpdatedAt, finalizedAt), token));
                if (finalized == StaleCommit)
                {
                    await Finish(IndexRunOutcome.Skipped, "stale_file", security: security);
                    return;
                }
                await Finish(finalized == 0 ? IndexRunOutcome.Superseded
                    : completedScan is null ? IndexRunOutcome.Failed
                    : skipped is null ? IndexRunOutcome.Succeeded : IndexRunOutcome.Skipped,
                    finalized == 1 ? skipped : null,
                    security: completedScan is not null || security.IsHighRisk ? security : null);
                return;
            }

            // Fast Lane succeeded and DeepSeek is configured: persist chunks & security scan immediately,
            // then hand off to Slow Lane (FileEnrichmentWorker) without wiping prior safe summary/tags.
            var storeChunksNow = !needsReview && security.RiskLevel == ContentSecurityScanner.RiskNone;
            DateTimeOffset? fastScanAt = needsReview ? null : scannedAt;
            var highRiskTags = security.IsHighRisk ? ContentSecurityScanner.ApplySecurityTags([], security) : Array.Empty<string>();
            var staged = await CommitIndexAsync(storeChunksNow, security, fastScanAt,
                stampedPolicyVersion: null, stampRevision: security.IsHighRisk || !needsReview, token => jobRow.ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.ExtractedText, text)
                    .SetProperty(x => x.FullContentHash, fullContentHash)
                    .SetProperty(x => x.IndexedRevisionId, job.TargetRevisionId)
                    .SetProperty(x => x.LexicalRevisionId, job.TargetRevisionId)
                    .SetProperty(x => x.LexicalPolicyVersion, policyVersion)
                    .SetProperty(x => x.LexicalState, LexicalIndexState.Complete)
                    .SetProperty(x => x.LexicalLeaseId, (Guid?)null)
                    .SetProperty(x => x.LexicalLeaseUntil, (DateTimeOffset?)null)
                    .SetProperty(x => x.LexicalErrorCode, (string?)null)
                    .SetProperty(x => x.EnrichmentState, EnrichmentState.Pending)
                    .SetProperty(x => x.EnrichmentLeaseId, (Guid?)null)
                    .SetProperty(x => x.EnrichmentLeaseUntil, (DateTimeOffset?)null)
                    .SetProperty(x => x.EnrichmentAttempts, 0)
                    .SetProperty(x => x.EnrichmentNextAttemptAt, scannedAt)
                    .SetProperty(x => x.EnrichmentErrorCode, (string?)null)
                    .SetProperty(x => x.GeneratedRevisionId, x => security.IsHighRisk ? null : x.GeneratedRevisionId)
                    .SetProperty(x => x.Summary, x => security.IsHighRisk ? null : x.Summary)
                    .SetProperty(x => x.Model, x => security.IsHighRisk ? null : x.Model)
                    .SetProperty(x => x.SystemFingerprint, x => security.IsHighRisk ? null : x.SystemFingerprint)
                    .SetProperty(x => x.Tags, x => security.IsHighRisk ? highRiskTags : x.Tags)
                    .SetProperty(x => x.SecurityRiskLevel, security.RiskLevel)
                    .SetProperty(x => x.SecurityCategories, security.Categories.ToArray())
                    .SetProperty(x => x.SecurityFindingsJson, security.SerializeFindingsJson())
                    .SetProperty(x => x.SecurityScannedAt, fastScanAt)
                    .SetProperty(x => x.PolicyVersion, x => security.IsHighRisk ? null : (x.GeneratedRevisionId == null ? null : x.PolicyVersion))
                    .SetProperty(x => x.State, FileIndexState.Pending)
                    .SetProperty(x => x.LeaseId, (Guid?)null)
                    .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                    .SetProperty(x => x.Attempts, 0)
                    .SetProperty(x => x.NextAttemptAt, scannedAt)
                    .SetProperty(x => x.LastErrorCode, (string?)null)
                    .SetProperty(x => x.UpdatedAt, scannedAt), token));

            if (staged == StaleCommit)
            {
                await Finish(IndexRunOutcome.Skipped, "stale_file", security: security);
                return;
            }
            await Finish(staged == 1 ? IndexRunOutcome.Succeeded : IndexRunOutcome.Superseded,
                security: fastScanAt is not null || security.IsHighRisk ? security : null);
            if (staged == 1)
                wakeupBus.Wake(IndexWakeupLane.FileSlow);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            var errorCode = IndexWorkerPolicy.ClassifyError(exception);
            logger.LogWarning(
                "File lexical attempt {Attempt}/{MaxAttempts} failed for {NodeId}: {ErrorCode} ({Reason})",
                nextAttempt, maxAttempts, job.FileNodeId, errorCode, exception.Message);
            var delaySeconds = IndexWorkerPolicy.RetryDelaySeconds(nextAttempt);
            var failedAt = clock.GetUtcNow();
            var exhausted = nextAttempt >= maxAttempts;
            var clearOnMissing = exhausted && errorCode == "blob_missing";

            await using (var failTx = await db.Database.BeginTransactionAsync(cancellationToken))
            {
                var failWorkspaceId = await db.FileNodes.AsNoTracking()
                    .Where(n => n.Id == job.FileNodeId)
                    .Select(n => (Guid?)n.WorkspaceId)
                    .SingleOrDefaultAsync(cancellationToken);
                if (failWorkspaceId is Guid wsId)
                    await FileSearchChunkMaintenance.LockWorkspaceAsync(db, wsId, cancellationToken);
                var updated = await db.FileSearchProjections.Where(x => x.FileNodeId == job.FileNodeId
                        && x.TargetRevisionId == job.TargetRevisionId && x.LexicalLeaseId == leaseId)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.LexicalState, exhausted ? LexicalIndexState.Complete : LexicalIndexState.Pending)
                        .SetProperty(x => x.LexicalPolicyVersion, x => exhausted ? null : x.LexicalPolicyVersion)
                        .SetProperty(x => x.LexicalLeaseId, (Guid?)null)
                        .SetProperty(x => x.LexicalLeaseUntil, (DateTimeOffset?)null)
                        .SetProperty(x => x.LexicalNextAttemptAt, failedAt.AddSeconds(delaySeconds))
                        .SetProperty(x => x.LexicalErrorCode, errorCode)
                        .SetProperty(x => x.EnrichmentState, x => exhausted ? EnrichmentState.Skipped : x.EnrichmentState)
                        .SetProperty(x => x.State, exhausted ? FileIndexState.Complete : FileIndexState.Pending)
                        .SetProperty(x => x.LeaseId, (Guid?)null)
                        .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                        .SetProperty(x => x.SecurityScannedAt, x => exhausted || clearOnMissing ? null : x.SecurityScannedAt)
                        .SetProperty(x => x.NextAttemptAt, failedAt.AddSeconds(delaySeconds))
                        .SetProperty(x => x.LastErrorCode, errorCode)
                        .SetProperty(x => x.UpdatedAt, failedAt), cancellationToken);
                if (updated == 1 && exhausted)
                {
                    await db.FileSearchChunks
                        .Where(c => c.FileNodeId == job.FileNodeId && c.RevisionId != job.TargetRevisionId)
                        .ExecuteDeleteAsync(cancellationToken);
                    await searchDocs.RefreshFileLexicalAsync(
                        job.FileNodeId, job.TargetRevisionId, extractedText: null,
                        securityRiskLevel: job.SecurityRiskLevel, lexicalChunksVerified: false, cancellationToken);
                }
                await failTx.CommitAsync(cancellationToken);
            }
            await Finish(IndexRunOutcome.Failed, errorCode, scanWithoutModel);
            await FileIndexWorker.RecordDiagnosticAsync(services, "file_lexical_index_worker", "file", job.FileNodeId,
                run.Id, nextAttempt, maxAttempts, exhausted, startedAt, failedAt, errorCode, exception);
        }
    }

    private async Task<bool> BackfillCompleteDocumentAsync(CairnDbContext db, CancellationToken cancellationToken)
    {
        var policyVersion = DeepSeekSummaryClient.PolicyVersion;
        var riskNone = ContentSecurityScanner.RiskNone;
        var candidate = (await db.FileSearchProjections.FromSqlInterpolated($"""
            SELECT * FROM file_search_projections
            WHERE "NeedsBackfill" = true
            ORDER BY "UpdatedAt"
            LIMIT 1
            """).AsNoTracking().ToListAsync(cancellationToken)).FirstOrDefault();
        if (candidate is null) return false;
        var revisionId = candidate.TargetRevisionId;
        var node = await db.FileNodes.AsNoTracking().SingleOrDefaultAsync(row => row.Id == candidate.FileNodeId
            && row.DeletedAt == null && row.CurrentRevisionId == revisionId
            && (row.Kind == FileNodeKind.Markdown || row.Kind == FileNodeKind.Html), cancellationToken);
        if (node is null)
        {
            var cleared = await db.FileSearchProjections.Where(row => row.FileNodeId == candidate.FileNodeId
                    && row.TargetRevisionId == revisionId
                    && row.NeedsBackfill
                    && (row.State != FileIndexState.Complete || row.LeaseId == null))
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.NeedsBackfill, false), cancellationToken);
            return cleared > 0;
        }
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        await FileSearchChunkMaintenance.LockWorkspaceAsync(db, node.WorkspaceId, cancellationToken);
        // Tagged so the concurrency test can pause deterministically after the candidate revision was
        // captured and before this authority re-read, proving the stale-revision fence below.
        var currentNode = await db.FileNodes.AsNoTracking().TagWith("backfill-authority-reread")
            .SingleOrDefaultAsync(row => row.Id == candidate.FileNodeId
                && row.DeletedAt == null && row.CurrentRevisionId == revisionId
                && (row.Kind == FileNodeKind.Markdown || row.Kind == FileNodeKind.Html), cancellationToken);
        if (currentNode is null || currentNode.WorkspaceId != node.WorkspaceId)
        {
            var released = await db.FileSearchProjections.Where(row => row.FileNodeId == candidate.FileNodeId
                    && row.State == FileIndexState.Complete && row.LeaseId == null
                    && row.TargetRevisionId == revisionId && row.IndexedRevisionId == revisionId)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(row => row.LastErrorCode, "stale_file")
                    .SetProperty(row => row.NeedsBackfill, false)
                    .SetProperty(row => row.UpdatedAt, clock.GetUtcNow()), cancellationToken);
            if (released == 1)
                await FileSearchChunkMaintenance.DeleteFileAsync(db, candidate.FileNodeId, cancellationToken);
            else
                await db.FileSearchProjections.Where(row => row.FileNodeId == candidate.FileNodeId
                        && row.TargetRevisionId == revisionId
                        && row.NeedsBackfill
                        && (row.State != FileIndexState.Complete || row.LeaseId == null))
                    .ExecuteUpdateAsync(set => set.SetProperty(row => row.NeedsBackfill, false), cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return true;
        }
        node = currentNode;
        var projection = db.FileSearchProjections.Where(row => row.FileNodeId == node.Id
            && row.State == FileIndexState.Complete && row.LeaseId == null
            && row.PolicyVersion == policyVersion
            && row.SecurityScannedAt != null && row.SecurityRiskLevel == riskNone
            && (row.LastErrorCode == null || row.LastErrorCode == "model_not_configured")
            && row.IndexedRevisionId == revisionId && row.TargetRevisionId == revisionId);
        var hasChunks = await db.FileSearchChunks.AnyAsync(row => row.FileNodeId == node.Id && row.RevisionId == revisionId, cancellationToken);
        var requeued = 0;
        if (hasChunks)
        {
            var hasNullVectors = await db.FileSearchChunks.AnyAsync(
                row => row.FileNodeId == node.Id && row.RevisionId == revisionId && row.TokenizedVector == null,
                cancellationToken);
            if (hasNullVectors)
            {
                var lexicalEligible = await db.FileSearchProjections.AnyAsync(row => row.FileNodeId == node.Id
                    && row.TargetRevisionId == revisionId
                    && row.IndexedRevisionId == revisionId
                    && row.LexicalState == LexicalIndexState.Complete
                    && row.LexicalRevisionId == revisionId
                    && row.LexicalPolicyVersion == policyVersion
                    && row.SecurityScannedAt != null
                    && row.SecurityRiskLevel == riskNone, cancellationToken);
                if (lexicalEligible)
                {
                    await FileSearchChunkMaintenance.BackfillNullVectorsAsync(
                        db, node.Id, revisionId, clock.GetUtcNow(), cancellationToken, tokenizer);
                }
            }
        }
        else
        {
            var now = clock.GetUtcNow();
            requeued = await projection.ExecuteUpdateAsync(set => set
                .SetProperty(row => row.State, FileIndexState.Pending)
                .SetProperty(row => row.LexicalState, LexicalIndexState.Pending)
                .SetProperty(row => row.LexicalAttempts, 0)
                .SetProperty(row => row.LexicalNextAttemptAt, now)
                .SetProperty(row => row.EnrichmentState, EnrichmentState.Pending)
                .SetProperty(row => row.EnrichmentAttempts, 0)
                .SetProperty(row => row.EnrichmentNextAttemptAt, now)
                .SetProperty(row => row.NeedsBackfill, false)
                .SetProperty(row => row.NextAttemptAt, now)
                .SetProperty(row => row.UpdatedAt, now)
                .SetProperty(row => row.Attempts, 0)
                .SetProperty(row => row.SecurityScannedAt, (DateTimeOffset?)null), cancellationToken);
        }
        if (requeued == 0)
        {
            await db.FileSearchProjections.Where(row => row.FileNodeId == node.Id
                    && row.TargetRevisionId == revisionId
                    && row.NeedsBackfill
                    && (row.State != FileIndexState.Complete || row.LeaseId == null))
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.NeedsBackfill, false), cancellationToken);
        }
        await tx.CommitAsync(cancellationToken);
        return true;
    }

    internal static Task StampRevisionSecurityAsync(
        CairnDbContext db,
        Guid revisionId,
        ContentSecurityAssessment security,
        DateTimeOffset? scannedAt,
        string? policyVersion,
        CancellationToken cancellationToken)
    {
        var categories = security.Categories.ToArray();
        var findingsJson = security.SerializeFindingsJson();
        return db.FileRevisions.Where(x => x.Id == revisionId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.SecurityRiskLevel, security.RiskLevel)
                .SetProperty(x => x.SecurityCategories, categories)
                .SetProperty(x => x.SecurityFindingsJson, findingsJson)
                .SetProperty(x => x.SecurityScannedAt, scannedAt)
                .SetProperty(x => x.SecurityPolicyVersion, policyVersion), cancellationToken);
    }
}
