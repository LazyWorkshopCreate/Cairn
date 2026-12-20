using System.Net;
using System.Text;
using Cairn.Server.Data;
using Cairn.Server.Diagnostics;
using Cairn.Server.Files;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Indexing;

public sealed class FileIndexWorker(IServiceScopeFactory scopes, ILogger<FileIndexWorker> logger,
    TimeProvider clock, Cairn.Server.Hosting.WriteFreeze freeze) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        do
        {
            try
            {
                for (var i = 0; i < 10 && !stoppingToken.IsCancellationRequested; i++)
                {
                    if (!await ProcessOnceAsync(stoppingToken)) break;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                logger.LogError(exception, "File index worker cycle failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task<bool> ProcessOnceAsync(CancellationToken cancellationToken)
    {
        using var writer = freeze.TryEnter();
        if (writer is null) return false;
        using var scope = scopes.CreateScope();
        return await ProcessOneAsync(scope.ServiceProvider, cancellationToken);
    }

    private async Task<bool> ProcessOneAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<CairnDbContext>();
        var configuration = services.GetRequiredService<IConfiguration>();
        var maxAttempts = IndexWorkerPolicy.GetMaxAttempts(configuration);
        var now = clock.GetUtcNow();
        await IndexRunRecorder.ExpireAsync(db, "file", now, cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE file_search_projections
            SET "State" = 2, "LeaseId" = NULL, "LeaseUntil" = NULL,
                "SecurityScannedAt" = CASE WHEN "PolicyVersion" = {DeepSeekSummaryClient.PolicyVersion}
                    THEN "SecurityScannedAt" END,
                "PolicyVersion" = {DeepSeekSummaryClient.PolicyVersion},
                "GeneratedRevisionId" = NULL, "Summary" = NULL, "Model" = NULL, "SystemFingerprint" = NULL,
                "Tags" = CASE WHEN "SecurityRiskLevel" = {ContentSecurityScanner.RiskHigh} THEN ARRAY(
                    SELECT tag FROM unnest("Tags") WITH ORDINALITY AS tags(tag, position)
                    WHERE btrim(tag) = {ContentSecurityScanner.HighRiskPrimaryTag} OR lower(btrim(tag)) LIKE 'security:%'
                        OR btrim(tag) LIKE '高危:%' OR btrim(tag) LIKE '高危：%'
                    ORDER BY position) ELSE ARRAY[]::text[] END,
                "LastErrorCode" = coalesce("LastErrorCode", 'index_retry_limit'), "UpdatedAt" = {now}
            WHERE ("State" = 0 OR ("State" = 1 AND "LeaseUntil" <= {now})) AND "Attempts" >= {maxAttempts}
            """, cancellationToken);
        FileSearchProjection? job;
        IndexRun? run = null;
        var nextAttempt = 0;
        var leaseId = Guid.NewGuid();
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            job = (await db.FileSearchProjections.FromSqlInterpolated($"""
                SELECT * FROM file_search_projections
                WHERE (("State" = 0 AND "NextAttemptAt" <= {now} AND "Attempts" < {maxAttempts})
                    OR ("State" = 1 AND "LeaseUntil" <= {now} AND "Attempts" < {maxAttempts})
                    OR ("State" = 2 AND "PolicyVersion" IS DISTINCT FROM {DeepSeekSummaryClient.PolicyVersion}
                        AND "NextAttemptAt" <= {now}))
                ORDER BY "NextAttemptAt", "UpdatedAt"
                LIMIT 1 FOR UPDATE SKIP LOCKED
                """).AsNoTracking().ToListAsync(cancellationToken)).FirstOrDefault();
            if (job is null)
            {
                await transaction.RollbackAsync(cancellationToken);
            }
            else
            {
            nextAttempt = job.State == FileIndexState.Complete ? 1 : job.Attempts + 1;
            var outdated = job.PolicyVersion != DeepSeekSummaryClient.PolicyVersion;
            var riskTags = job.SecurityRiskLevel == ContentSecurityScanner.RiskHigh
                ? job.Tags.Where(ContentSecurityScanner.IsHighRiskTag).ToArray() : [];
            await db.FileSearchProjections.Where(x => x.FileNodeId == job.FileNodeId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.State, FileIndexState.Leased)
                    .SetProperty(x => x.LeaseId, leaseId)
                    .SetProperty(x => x.LeaseUntil, now.AddMinutes(2))
                    .SetProperty(x => x.SecurityScannedAt, (DateTimeOffset?)null)
                    .SetProperty(x => x.GeneratedRevisionId, x => outdated ? null : x.GeneratedRevisionId)
                    .SetProperty(x => x.Summary, x => outdated ? null : x.Summary)
                    .SetProperty(x => x.Model, x => outdated ? null : x.Model)
                    .SetProperty(x => x.SystemFingerprint, x => outdated ? null : x.SystemFingerprint)
                    .SetProperty(x => x.Tags, x => outdated ? riskTags : x.Tags)
                    .SetProperty(x => x.Attempts, nextAttempt)
                    .SetProperty(x => x.UpdatedAt, now), cancellationToken);
            run = await IndexRunRecorder.StartAsync(db, "file", job.FileNodeId,
                job.TargetRevisionId, nextAttempt, now, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            }
        }
        if (job is null)
            return await BackfillCompleteDocumentAsync(db, cancellationToken);

        Task Finish(IndexRunOutcome outcome, string? errorCode = null, string? model = null,
            TokenUsage? usage = null, ContentSecurityAssessment? security = null) => IndexRunRecorder.FinishAsync(db, run!, outcome,
                clock.GetUtcNow(), model, usage, errorCode, cancellationToken, security);
        var modelAttempted = false;
        ContentSecurityAssessment? scanWithoutModel = null;
        try
        {
            var node = await db.FileNodes.AsNoTracking().SingleOrDefaultAsync(x =>
                x.Id == job.FileNodeId && x.DeletedAt == null && x.CurrentRevisionId == job.TargetRevisionId,
                cancellationToken);
            if (node is null)
            {
                await using var staleTx = await db.Database.BeginTransactionAsync(cancellationToken);
                var released = await db.FileSearchProjections.Where(x => x.FileNodeId == job.FileNodeId
                        && x.TargetRevisionId == job.TargetRevisionId && x.LeaseId == leaseId)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.State, FileIndexState.Complete)
                        .SetProperty(x => x.LeaseId, (Guid?)null)
                        .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                        .SetProperty(x => x.PolicyVersion, DeepSeekSummaryClient.PolicyVersion)
                        .SetProperty(x => x.LastErrorCode, "stale_file")
                        .SetProperty(x => x.UpdatedAt, clock.GetUtcNow()), cancellationToken);
                if (released == 1)
                    await FileSearchChunkMaintenance.DeleteFileAsync(db, job.FileNodeId, cancellationToken);
                await staleTx.CommitAsync(cancellationToken);
                await Finish(released == 1 ? IndexRunOutcome.Skipped : IndexRunOutcome.Superseded,
                    released == 1 ? "stale_file" : null);
                return true;
            }
            var revision = await db.FileRevisions.AsNoTracking().SingleAsync(x =>
                x.Id == job.TargetRevisionId && x.FileNodeId == node.Id, cancellationToken);
            var bytes = await services.GetRequiredService<IImmutableBlobStore>()
                .ReadAsync(revision.BlobKey, cancellationToken);
            var rawSource = new UTF8Encoding(false, true).GetString(bytes);
            var rawScan = ContentSecurityScanner.ScanRaw(rawSource, node.Kind, isSite: false);

            var text = job.IndexedRevisionId == job.TargetRevisionId && job.PolicyVersion == DeepSeekSummaryClient.PolicyVersion
                ? job.ExtractedText : null;
            text ??= await IndexTextExtractor.ExtractAsync(rawSource, node.Kind);
            var jobRow = db.FileSearchProjections.Where(x => x.FileNodeId == job.FileNodeId
                && x.TargetRevisionId == job.TargetRevisionId && x.LeaseId == leaseId);

            const int StaleCommit = -1;
            async Task<int> CommitIndexAsync(bool storeChunks, ContentSecurityAssessment security, DateTimeOffset? stampedAt,
                string? policyVersion, bool stampRevision, Func<CancellationToken, Task<int>> update)
            {
                await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
                await FileSearchChunkMaintenance.LockWorkspaceAsync(db, node.WorkspaceId, cancellationToken);
                // The node may have been moved, renamed, deleted, or advanced while the model was running.
                // Only the state observed under the workspace lock may decide classification and destination.
                var currentNode = await db.FileNodes.AsNoTracking().SingleOrDefaultAsync(item => item.Id == job.FileNodeId
                    && item.DeletedAt == null && item.CurrentRevisionId == job.TargetRevisionId, cancellationToken);
                if (currentNode is null || currentNode.WorkspaceId != node.WorkspaceId)
                {
                    // Fence the projection update on this exact job before touching chunks. A retargeted
                    // projection (newer revision, different lease) must keep its own chunks untouched.
                    var released = await db.FileSearchProjections.Where(row => row.FileNodeId == job.FileNodeId
                            && row.TargetRevisionId == job.TargetRevisionId && row.LeaseId == leaseId)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(row => row.State, FileIndexState.Complete)
                            .SetProperty(row => row.LeaseId, (Guid?)null)
                            .SetProperty(row => row.LeaseUntil, (DateTimeOffset?)null)
                            .SetProperty(row => row.PolicyVersion, DeepSeekSummaryClient.PolicyVersion)
                            .SetProperty(row => row.LastErrorCode, "stale_file")
                            .SetProperty(row => row.UpdatedAt, clock.GetUtcNow()), cancellationToken);
                    if (released == 1)
                        await FileSearchChunkMaintenance.DeleteFileAsync(db, job.FileNodeId, cancellationToken);
                    await tx.CommitAsync(cancellationToken);
                    return released == 1 ? StaleCommit : 0;
                }
                node = currentNode;
                var changed = await update(cancellationToken);
                // The caller's update clears LeaseId, so a follow-up write cannot reuse jobRow.
                var committed = db.FileSearchProjections.Where(row => row.FileNodeId == job.FileNodeId
                    && row.TargetRevisionId == job.TargetRevisionId);
                var store = storeChunks && rawScan.IsComplete && security.RiskLevel == ContentSecurityScanner.RiskNone;
                if (changed == 1 && store)
                {
                    var count = await FileSearchChunkMaintenance.ReplaceAsync(db, node, job.TargetRevisionId, rawSource,
                        clock.GetUtcNow(), cancellationToken);
                    if (count == 0)
                        await committed.ExecuteUpdateAsync(setters => setters
                            .SetProperty(row => row.LastErrorCode, FileSearchChunkMaintenance.NoChunksErrorCode), cancellationToken);
                }
                else if (changed == 1)
                    await FileSearchChunkMaintenance.DeleteFileAsync(db, job.FileNodeId, cancellationToken);
                if (changed == 1 && stampRevision)
                    await StampRevisionSecurityAsync(db, job.TargetRevisionId, security, stampedAt, policyVersion, cancellationToken);
                await tx.CommitAsync(cancellationToken);
                return changed;
            }

            var empty = string.IsNullOrWhiteSpace(text);
            if (!empty && rawScan.IsComplete && !rawScan.HasSignals && job.IndexedRevisionId != job.TargetRevisionId
                && job.GeneratedRevisionId is not null && job.SecurityRiskLevel == ContentSecurityScanner.RiskNone
                && job.PolicyVersion == DeepSeekSummaryClient.PolicyVersion && job.Summary is not null && job.Model is not null
                && IndexChangePolicy.CanReuseGeneratedMetadata(job.ExtractedText, text))
            {
                var indexedAt = clock.GetUtcNow();
                // Keep the actual generating version. The new revision is eligible only for its own scanned text.
                var reused = await CommitIndexAsync(storeChunks: true, ContentSecurityAssessment.Safe, indexedAt,
                    DeepSeekSummaryClient.PolicyVersion, stampRevision: true, token => jobRow.ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.ExtractedText, text)
                    .SetProperty(x => x.IndexedRevisionId, job.TargetRevisionId)
                    .SetProperty(x => x.SecurityScannedAt, indexedAt)
                    .SetProperty(x => x.State, FileIndexState.Complete)
                    .SetProperty(x => x.LeaseId, (Guid?)null)
                    .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                    .SetProperty(x => x.LastErrorCode, (string?)null)
                    .SetProperty(x => x.UpdatedAt, indexedAt), token));
                if (reused == StaleCommit)
                {
                    await Finish(IndexRunOutcome.Skipped, "stale_file", security: ContentSecurityAssessment.Safe);
                    return true;
                }
                await Finish(reused == 1 ? IndexRunOutcome.Skipped : IndexRunOutcome.Superseded,
                    reused == 1 ? "metadata_reused" : null, security: ContentSecurityAssessment.Safe);
                return true;
            }

            var deterministic = rawScan.ToDeterministicAssessment();
            var security = IndexWorkerPolicy.RetainKnownHighRisk(deterministic,
                job.SecurityRiskLevel, job.SecurityCategories, job.SecurityFindingsJson);
            scanWithoutModel = security;
            var tags = security.IsHighRisk
                ? ContentSecurityScanner.ApplySecurityTags([], security)
                : Array.Empty<string>();
            var scannedAt = clock.GetUtcNow();
            var staged = await jobRow.ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.ExtractedText, text)
                .SetProperty(x => x.IndexedRevisionId, job.TargetRevisionId)
                .SetProperty(x => x.GeneratedRevisionId, (Guid?)null)
                .SetProperty(x => x.Summary, (string?)null)
                .SetProperty(x => x.Model, (string?)null)
                .SetProperty(x => x.SystemFingerprint, (string?)null)
                .SetProperty(x => x.Tags, tags)
                .SetProperty(x => x.SecurityRiskLevel, security.RiskLevel)
                .SetProperty(x => x.SecurityCategories, security.Categories.ToArray())
                .SetProperty(x => x.SecurityFindingsJson, security.SerializeFindingsJson())
                .SetProperty(x => x.SecurityScannedAt, security.IsHighRisk && rawScan.IsComplete ? scannedAt : (DateTimeOffset?)null)
                .SetProperty(x => x.UpdatedAt, scannedAt), cancellationToken);
            if (staged == 0) { await Finish(IndexRunOutcome.Superseded); return true; }
            if (security.IsHighRisk)
                await StampRevisionSecurityAsync(db, job.TargetRevisionId, security,
                    rawScan.IsComplete ? scannedAt : null, null, cancellationToken);
            if (deterministic.IsHighRisk)
                await RecordSecurityAlertAsync(services, "file", node.Id, node.Name, run!.Id, scannedAt, security);

            var callContext = ModelCallContext.ForIndexRun(run!.Id);
            var needsReview = !security.IsHighRisk && rawScan.HasSignals;
            var modelConfigured = IndexWorkerPolicy.HasModelApiKey(configuration);
            var skipped = !rawScan.IsComplete ? "security_scan_incomplete"
                : needsReview && (empty || !modelConfigured) ? "security_scan_unresolved"
                : empty ? (security.IsHighRisk ? null : "empty_text")
                : !modelConfigured ? "model_not_configured"
                : null;
            if (empty || skipped is not null)
            {
                if (skipped == "model_not_configured")
                    await services.GetRequiredService<ModelCallAttemptRecorder>().SkipAsync(callContext, "deepseek",
                        DeepSeekSummaryClient.RequestedModel, skipped, cancellationToken);
                var finalizedAt = clock.GetUtcNow();
                var storeWithoutModel = !empty && skipped == "model_not_configured"
                    && security.RiskLevel == ContentSecurityScanner.RiskNone;
                DateTimeOffset? completedScan = skipped is "security_scan_incomplete" or "security_scan_unresolved"
                    ? null : scannedAt;
                var finalized = await CommitIndexAsync(storeWithoutModel, security, completedScan,
                    completedScan is null ? null : DeepSeekSummaryClient.PolicyVersion, stampRevision: true, token => jobRow.ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.State, FileIndexState.Complete)
                    .SetProperty(x => x.LeaseId, (Guid?)null)
                    .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                    .SetProperty(x => x.PolicyVersion, DeepSeekSummaryClient.PolicyVersion)
                    .SetProperty(x => x.SecurityScannedAt, completedScan)
                    .SetProperty(x => x.LastErrorCode, skipped)
                    .SetProperty(x => x.UpdatedAt, finalizedAt), token));
                if (finalized == StaleCommit)
                {
                    await Finish(IndexRunOutcome.Skipped, "stale_file", security: security);
                    return true;
                }
                await Finish(finalized == 0 ? IndexRunOutcome.Superseded
                    : completedScan is null ? IndexRunOutcome.Failed
                    : skipped is null ? IndexRunOutcome.Succeeded : IndexRunOutcome.Skipped,
                    finalized == 1 ? skipped : null, security: completedScan is not null || security.IsHighRisk ? security : null);
                return true;
            }

            modelAttempted = true;
            var metadata = await services.GetRequiredService<DeepSeekSummaryClient>()
                .GenerateAsync(text, callContext, cancellationToken, rawScan,
                    requireExplicitClearance: job.SecurityRiskLevel == ContentSecurityScanner.RiskHigh);
            var modelSecurity = metadata.Security.IsHighRisk
                ? IndexWorkerPolicy.RetainKnownHighRisk(metadata.Security, job.SecurityRiskLevel,
                    job.SecurityCategories, job.SecurityFindingsJson)
                : metadata.Security;
            var modelTags = ContentSecurityScanner.ApplySecurityTags(metadata.Tags, modelSecurity);
            var completedAt = clock.GetUtcNow();
            var completed = await CommitIndexAsync(modelSecurity.RiskLevel == ContentSecurityScanner.RiskNone,
                modelSecurity, completedAt, metadata.PolicyVersion, stampRevision: true, token => jobRow
                .ExecuteUpdateAsync(setters => setters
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
                    .SetProperty(x => x.State, FileIndexState.Complete)
                    .SetProperty(x => x.LeaseId, (Guid?)null)
                    .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                    .SetProperty(x => x.LastErrorCode, (string?)null)
                    .SetProperty(x => x.UpdatedAt, completedAt), token));
            if (completed == StaleCommit)
            {
                await Finish(IndexRunOutcome.Skipped, "stale_file", model: metadata.Model,
                    usage: metadata.Usage, security: modelSecurity);
                return true;
            }
            await Finish(completed == 1 ? IndexRunOutcome.Succeeded : IndexRunOutcome.Superseded,
                model: metadata.Model, usage: metadata.Usage, security: modelSecurity);
            if (completed == 1 && modelSecurity.IsHighRisk
                && (!deterministic.IsHighRisk || modelSecurity.Findings.Any(finding => finding.Source != "rule")))
            {
                logger.LogWarning(
                    "High-risk content detected in file {NodeId} ({FileName}): categories={Categories}, findings={Count}",
                    node.Id, node.Name, string.Join(",", modelSecurity.Categories), modelSecurity.Findings.Count);
                await RecordSecurityAlertAsync(services, "file", node.Id, node.Name, run!.Id, completedAt, modelSecurity);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            var errorCode = IndexWorkerPolicy.ClassifyError(exception);
            var dsException = exception as DeepSeekSummaryException;
            logger.LogWarning(
                "File index attempt {Attempt}/{MaxAttempts} failed for {NodeId}: {ErrorCode} ({Reason})",
                nextAttempt, maxAttempts, job.FileNodeId, errorCode, exception.Message);
            var delaySeconds = IndexWorkerPolicy.RetryDelaySeconds(nextAttempt);
            var failedAt = clock.GetUtcNow();
            var exhausted = nextAttempt >= maxAttempts;
            var riskTags = scanWithoutModel is { IsHighRisk: true } assessment
                ? ContentSecurityScanner.ApplySecurityTags([], assessment)
                : job.SecurityRiskLevel == ContentSecurityScanner.RiskHigh
                    ? job.Tags.Where(ContentSecurityScanner.IsHighRiskTag).ToArray() : [];
            await db.FileSearchProjections.Where(x => x.FileNodeId == job.FileNodeId
                    && x.TargetRevisionId == job.TargetRevisionId && x.LeaseId == leaseId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.State, exhausted ? FileIndexState.Complete : FileIndexState.Pending)
                    .SetProperty(x => x.LeaseId, (Guid?)null)
                    .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                    .SetProperty(x => x.PolicyVersion, exhausted ? DeepSeekSummaryClient.PolicyVersion : job.PolicyVersion)
                    .SetProperty(x => x.GeneratedRevisionId, x => exhausted ? null : x.GeneratedRevisionId)
                    .SetProperty(x => x.Summary, x => exhausted ? null : x.Summary)
                    .SetProperty(x => x.Model, x => exhausted ? null : x.Model)
                    .SetProperty(x => x.SystemFingerprint, x => exhausted ? null : x.SystemFingerprint)
                    .SetProperty(x => x.Tags, x => exhausted ? riskTags : x.Tags)
                    .SetProperty(x => x.NextAttemptAt, failedAt.AddSeconds(delaySeconds))
                    .SetProperty(x => x.LastErrorCode, errorCode)
                    .SetProperty(x => x.UpdatedAt, failedAt), cancellationToken);
            await Finish(IndexRunOutcome.Failed, errorCode,
                modelAttempted ? "deepseek-flash" : null,
                dsException?.Usage, scanWithoutModel);
            await RecordDiagnosticAsync(services, "file_index_worker", "file", job.FileNodeId,
                run!.Id, nextAttempt, maxAttempts, exhausted, now, failedAt, errorCode, exception);
        }
        return true;
    }

    private async Task<bool> BackfillCompleteDocumentAsync(CairnDbContext db, CancellationToken cancellationToken)
    {
        var policyVersion = DeepSeekSummaryClient.PolicyVersion;
        var riskNone = ContentSecurityScanner.RiskNone;
        var candidate = (await db.FileSearchProjections.FromSqlInterpolated($"""
            SELECT projection.* FROM file_search_projections AS projection
            JOIN file_nodes AS node ON node."Id" = projection."FileNodeId"
            WHERE projection."State" = 2
                AND projection."PolicyVersion" = {policyVersion}
                AND projection."SecurityScannedAt" IS NOT NULL
                AND projection."SecurityRiskLevel" = {riskNone}
                AND (projection."LastErrorCode" IS NULL OR projection."LastErrorCode" = 'model_not_configured')
                AND node."DeletedAt" IS NULL
                AND node."Kind" IN (1, 2)
                AND node."CurrentRevisionId" IS NOT NULL
                AND node."CurrentRevisionId" = projection."IndexedRevisionId"
                AND projection."TargetRevisionId" = node."CurrentRevisionId"
                AND NOT EXISTS (
                    SELECT 1 FROM file_search_chunks AS chunk
                    WHERE chunk."FileNodeId" = node."Id" AND chunk."RevisionId" = node."CurrentRevisionId")
            ORDER BY projection."UpdatedAt"
            LIMIT 1
            """).AsNoTracking().ToListAsync(cancellationToken)).FirstOrDefault();
        if (candidate is null) return false;
        var node = await db.FileNodes.AsNoTracking().SingleOrDefaultAsync(row => row.Id == candidate.FileNodeId
            && row.DeletedAt == null && row.CurrentRevisionId != null
            && (row.Kind == FileNodeKind.Markdown || row.Kind == FileNodeKind.Html), cancellationToken);
        if (node?.CurrentRevisionId is not Guid revisionId) return false;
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
            // Only the still-complete projection for this exact revision may release its chunks; a newer
            // revision that already took over the projection keeps its indexed chunks.
            var released = await db.FileSearchProjections.Where(row => row.FileNodeId == candidate.FileNodeId
                    && row.State == FileIndexState.Complete && row.LeaseId == null
                    && row.TargetRevisionId == revisionId && row.IndexedRevisionId == revisionId)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(row => row.LastErrorCode, "stale_file")
                    .SetProperty(row => row.UpdatedAt, clock.GetUtcNow()), cancellationToken);
            if (released == 1)
                await FileSearchChunkMaintenance.DeleteFileAsync(db, candidate.FileNodeId, cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return true;
        }
        node = currentNode;
        var projection = db.FileSearchProjections.Where(row => row.FileNodeId == node.Id
            && row.State == FileIndexState.Complete && row.PolicyVersion == policyVersion
            && row.SecurityScannedAt != null && row.SecurityRiskLevel == riskNone
            && (row.LastErrorCode == null || row.LastErrorCode == "model_not_configured")
            && row.IndexedRevisionId == revisionId && row.TargetRevisionId == revisionId);
        var hasChunks = await db.FileSearchChunks.AnyAsync(row => row.FileNodeId == node.Id && row.RevisionId == revisionId, cancellationToken);
        if (!hasChunks)
        {
            // Rebuild through the regular lease and full assessment before restoring chunk eligibility.
            var now = clock.GetUtcNow();
            await projection.ExecuteUpdateAsync(set => set
                .SetProperty(row => row.State, FileIndexState.Pending)
                .SetProperty(row => row.NextAttemptAt, now)
                .SetProperty(row => row.UpdatedAt, now)
                .SetProperty(row => row.Attempts, 0)
                .SetProperty(row => row.SecurityScannedAt, (DateTimeOffset?)null), cancellationToken);
        }
        await tx.CommitAsync(cancellationToken);
        return true;
    }

    private static Task StampRevisionSecurityAsync(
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
