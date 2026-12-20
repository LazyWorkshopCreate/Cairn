using System.Text;
using Cairn.Server.Data;
using Cairn.Server.Diagnostics;
using Cairn.Server.Files;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Indexing;

public sealed class SiteIndexWorker(IServiceScopeFactory scopes, ILogger<SiteIndexWorker> logger,
    TimeProvider clock, Cairn.Server.Hosting.WriteFreeze freeze) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        do
        {
            try
            {
                for (var i = 0; i < 5 && !stoppingToken.IsCancellationRequested; i++)
                {
                    if (!await ProcessOnceAsync(stoppingToken)) break;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception) { logger.LogError(exception, "Site index worker cycle failed"); }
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
        await IndexRunRecorder.ExpireAsync(db, "site", now, cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE site_search_projections
            SET "State" = 2, "LeaseId" = NULL, "LeaseUntil" = NULL,
                "SecurityScannedAt" = CASE WHEN "PolicyVersion" = {SiteSearchProjection.CurrentPolicyVersion}
                    THEN "SecurityScannedAt" END,
                "PolicyVersion" = {SiteSearchProjection.CurrentPolicyVersion},
                "GeneratedReleaseId" = NULL, "Summary" = NULL, "Model" = NULL, "SystemFingerprint" = NULL,
                "Tags" = CASE WHEN "SecurityRiskLevel" = {ContentSecurityScanner.RiskHigh} THEN ARRAY(
                    SELECT tag FROM unnest("Tags") WITH ORDINALITY AS tags(tag, position)
                    WHERE btrim(tag) = {ContentSecurityScanner.HighRiskPrimaryTag} OR lower(btrim(tag)) LIKE 'security:%'
                        OR btrim(tag) LIKE '高危:%' OR btrim(tag) LIKE '高危：%'
                    ORDER BY position) ELSE ARRAY[]::text[] END,
                "LastErrorCode" = coalesce("LastErrorCode", 'index_retry_limit'), "UpdatedAt" = {now}
            WHERE ("State" = 0 OR ("State" = 1 AND "LeaseUntil" <= {now})) AND "Attempts" >= {maxAttempts}
            """, cancellationToken);
        SiteSearchProjection? job;
        IndexRun? run;
        int nextAttempt;
        var leaseId = Guid.NewGuid();
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            job = (await db.SiteSearchProjections.FromSqlInterpolated($"""
                SELECT * FROM site_search_projections
                WHERE (("State" = 0 AND "NextAttemptAt" <= {now} AND "Attempts" < {maxAttempts})
                    OR ("State" = 1 AND "LeaseUntil" <= {now} AND "Attempts" < {maxAttempts})
                    OR ("State" = 2 AND "PolicyVersion" IS DISTINCT FROM {SiteSearchProjection.CurrentPolicyVersion}
                        AND "NextAttemptAt" <= {now}))
                ORDER BY "NextAttemptAt", "UpdatedAt"
                LIMIT 1 FOR UPDATE SKIP LOCKED
                """).AsNoTracking().ToListAsync(cancellationToken)).FirstOrDefault();
            if (job is null) return false;
            nextAttempt = job.State == FileIndexState.Complete ? 1 : job.Attempts + 1;
            var outdated = job.PolicyVersion != SiteSearchProjection.CurrentPolicyVersion;
            var riskTags = job.SecurityRiskLevel == ContentSecurityScanner.RiskHigh
                ? job.Tags.Where(ContentSecurityScanner.IsHighRiskTag).ToArray() : [];
            await db.SiteSearchProjections.Where(x => x.SiteId == job.SiteId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.State, FileIndexState.Leased)
                    .SetProperty(x => x.LeaseId, leaseId)
                    .SetProperty(x => x.LeaseUntil, now.AddMinutes(2))
                    .SetProperty(x => x.SecurityScannedAt, (DateTimeOffset?)null)
                    .SetProperty(x => x.GeneratedReleaseId, x => outdated ? null : x.GeneratedReleaseId)
                    .SetProperty(x => x.Summary, x => outdated ? null : x.Summary)
                    .SetProperty(x => x.Model, x => outdated ? null : x.Model)
                    .SetProperty(x => x.SystemFingerprint, x => outdated ? null : x.SystemFingerprint)
                    .SetProperty(x => x.Tags, x => outdated ? riskTags : x.Tags)
                    .SetProperty(x => x.Attempts, nextAttempt)
                    .SetProperty(x => x.UpdatedAt, now), cancellationToken);
            run = await IndexRunRecorder.StartAsync(db, "site", job.SiteId,
                job.TargetReleaseId, nextAttempt, now, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        Task Finish(IndexRunOutcome outcome, string? errorCode = null, string? model = null,
            TokenUsage? usage = null, ContentSecurityAssessment? security = null) => IndexRunRecorder.FinishAsync(db, run!, outcome,
                clock.GetUtcNow(), model, usage, errorCode, cancellationToken, security);
        var modelAttempted = false;
        ContentSecurityAssessment? scanWithoutModel = null;
        try
        {
            var site = await (from current in db.Sites.AsNoTracking()
                join release in db.SiteReleases.AsNoTracking() on current.CurrentReleaseId equals (Guid?)release.Id
                where current.Id == job.SiteId && release.Id == job.TargetReleaseId && release.SiteId == current.Id
                select new { current.Id, current.Title, release.SecurityRiskLevel, release.SecurityCategories, release.SecurityFindingsJson })
                .SingleOrDefaultAsync(cancellationToken);
            if (site is null)
            {
                var released = await db.SiteSearchProjections.Where(x => x.SiteId == job.SiteId
                        && x.TargetReleaseId == job.TargetReleaseId && x.LeaseId == leaseId)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.State, FileIndexState.Complete)
                        .SetProperty(x => x.LeaseId, (Guid?)null)
                        .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                        .SetProperty(x => x.PolicyVersion, SiteSearchProjection.CurrentPolicyVersion)
                        .SetProperty(x => x.LastErrorCode, "stale_site")
                        .SetProperty(x => x.UpdatedAt, clock.GetUtcNow()), cancellationToken);
                await Finish(released == 1 ? IndexRunOutcome.Skipped : IndexRunOutcome.Superseded,
                    released == 1 ? "stale_site" : null);
                return true;
            }
            var assets = await db.SiteAssets.AsNoTracking().Where(x => x.SiteReleaseId == job.TargetReleaseId
                    && x.ContentType.StartsWith("text/html"))
                .OrderBy(x => x.Path).Select(x => x.BlobKey).ToListAsync(cancellationToken);
            var confirmedSignals = new Dictionary<string, RawSecuritySignal>(StringComparer.Ordinal);
            var suspiciousSignals = new List<RawSecuritySignal>();
            var scanComplete = true;
            var parts = new List<string>();
            var textLength = 0;
            var blobs = services.GetRequiredService<IImmutableBlobStore>();
            var needExtract = job.IndexedReleaseId != job.TargetReleaseId || job.ExtractedText is null
                || job.PolicyVersion != SiteSearchProjection.CurrentPolicyVersion;
            foreach (var blobKey in assets)
            {
                await using var stream = blobs.OpenRead(blobKey);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var html = await reader.ReadToEndAsync(cancellationToken);
                // Assess each whole asset even after the searchable text reaches its limit.
                var assetScan = ContentSecurityScanner.ScanRaw(html, FileNodeKind.Html, isSite: true);
                scanComplete &= assetScan.IsComplete;
                foreach (var signal in assetScan.Signals)
                {
                    if (signal.HighConfidence)
                        confirmedSignals.TryAdd(signal.RuleId, signal);
                    else if (suspiciousSignals.Count <= RawSecurityScanResult.MaxPromptHints)
                        suspiciousSignals.Add(signal);
                }
                if (needExtract && textLength < 20_000)
                {
                    var extracted = await IndexTextExtractor.ExtractAsync(html[..Math.Min(html.Length, 200_000)], FileNodeKind.Html);
                    if (extracted.Length > 0) { parts.Add(extracted); textLength += extracted.Length; }
                }
            }
            var rawScan = new RawSecurityScanResult([.. confirmedSignals.Values, .. suspiciousSignals], scanComplete);

            var text = job.IndexedReleaseId == job.TargetReleaseId && job.PolicyVersion == SiteSearchProjection.CurrentPolicyVersion
                ? job.ExtractedText : null;
            if (text is null)
            {
                text = string.Join(' ', parts);
                if (text.Length > 20_000) text = text[..20_000];
            }
            var jobRow = db.SiteSearchProjections.Where(x => x.SiteId == job.SiteId
                && x.TargetReleaseId == job.TargetReleaseId && x.LeaseId == leaseId);

            var empty = string.IsNullOrWhiteSpace(text);
            var knownHighRisk = site.SecurityRiskLevel == ContentSecurityScanner.RiskHigh
                || job.SecurityRiskLevel == ContentSecurityScanner.RiskHigh;
            if (!empty && rawScan.IsComplete && !rawScan.HasSignals && !knownHighRisk && job.IndexedReleaseId != job.TargetReleaseId
                && job.GeneratedReleaseId is not null && job.SecurityRiskLevel == ContentSecurityScanner.RiskNone
                && job.PolicyVersion == SiteSearchProjection.CurrentPolicyVersion && job.Summary is not null && job.Model is not null
                && IndexChangePolicy.CanReuseGeneratedMetadata(job.ExtractedText, text))
            {
                var indexedAt = clock.GetUtcNow();
                // Keep the actual generating version. The new revision is eligible only for its own scanned text.
                var reused = await jobRow.ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.ExtractedText, text)
                    .SetProperty(x => x.IndexedReleaseId, job.TargetReleaseId)
                    .SetProperty(x => x.SecurityScannedAt, indexedAt)
                    .SetProperty(x => x.State, FileIndexState.Complete)
                    .SetProperty(x => x.LeaseId, (Guid?)null)
                    .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                    .SetProperty(x => x.LastErrorCode, (string?)null)
                    .SetProperty(x => x.UpdatedAt, indexedAt), cancellationToken);
                await Finish(reused == 1 ? IndexRunOutcome.Skipped : IndexRunOutcome.Superseded,
                    reused == 1 ? "metadata_reused" : null, security: ContentSecurityAssessment.Safe);
                return true;
            }

            var deterministic = rawScan.ToDeterministicAssessment();
            var security = IndexWorkerPolicy.RetainKnownHighRisk(deterministic,
                job.SecurityRiskLevel, job.SecurityCategories, job.SecurityFindingsJson);
            security = IndexWorkerPolicy.RetainKnownHighRisk(security,
                site.SecurityRiskLevel, site.SecurityCategories, site.SecurityFindingsJson);
            scanWithoutModel = security;
            var tags = security.IsHighRisk
                ? ContentSecurityScanner.ApplySecurityTags([], security)
                : Array.Empty<string>();
            var scannedAt = clock.GetUtcNow();
            var staged = await ApplyAssessmentAsync(security, persist: security.IsHighRisk, () =>
                jobRow.ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.ExtractedText, text)
                .SetProperty(x => x.IndexedReleaseId, job.TargetReleaseId)
                .SetProperty(x => x.GeneratedReleaseId, (Guid?)null)
                .SetProperty(x => x.Summary, (string?)null)
                .SetProperty(x => x.Model, (string?)null)
                .SetProperty(x => x.SystemFingerprint, (string?)null)
                .SetProperty(x => x.Tags, tags)
                .SetProperty(x => x.SecurityRiskLevel, security.RiskLevel)
                .SetProperty(x => x.SecurityCategories, security.Categories.ToArray())
                .SetProperty(x => x.SecurityFindingsJson, security.SerializeFindingsJson())
                .SetProperty(x => x.SecurityScannedAt, security.IsHighRisk && rawScan.IsComplete ? scannedAt : (DateTimeOffset?)null)
                .SetProperty(x => x.UpdatedAt, scannedAt), cancellationToken));
            if (staged == 0) { await Finish(IndexRunOutcome.Superseded); return true; }
            if (deterministic.IsHighRisk)
                await FileIndexWorker.RecordSecurityAlertAsync(services, "site", site.Id, site.Title, run!.Id, scannedAt, security);

            var callContext = ModelCallContext.ForIndexRun(run!.Id);
            var needsReview = !security.IsHighRisk && rawScan.HasSignals;
            // Clearance requires shipping every suspicious asset's signal in the model request.
            var reviewFits = suspiciousSignals.Count <= RawSecurityScanResult.MaxPromptHints;
            var modelConfigured = IndexWorkerPolicy.HasModelApiKey(configuration);
            var skipped = !rawScan.IsComplete ? "security_scan_incomplete"
                : needsReview && (empty || !modelConfigured || !reviewFits) ? "security_scan_unresolved"
                : empty ? (security.IsHighRisk ? null : "empty_text")
                : !modelConfigured ? "model_not_configured"
                : null;
            if (empty || skipped is not null)
            {
                if (skipped == "model_not_configured")
                    await services.GetRequiredService<ModelCallAttemptRecorder>().SkipAsync(callContext, "deepseek",
                        DeepSeekSummaryClient.RequestedModel, skipped, cancellationToken);
                DateTimeOffset? completedScan = skipped is "security_scan_incomplete" or "security_scan_unresolved"
                    ? null : scannedAt;
                var finalized = await jobRow.ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.State, FileIndexState.Complete)
                    .SetProperty(x => x.LeaseId, (Guid?)null)
                    .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                    .SetProperty(x => x.PolicyVersion, SiteSearchProjection.CurrentPolicyVersion)
                    .SetProperty(x => x.SecurityScannedAt, completedScan)
                    .SetProperty(x => x.LastErrorCode, skipped)
                    .SetProperty(x => x.UpdatedAt, clock.GetUtcNow()), cancellationToken);
                await Finish(finalized == 0 ? IndexRunOutcome.Superseded
                    : completedScan is null ? IndexRunOutcome.Failed
                    : skipped is null ? IndexRunOutcome.Succeeded : IndexRunOutcome.Skipped,
                    finalized == 1 ? skipped : null, security: completedScan is not null || security.IsHighRisk ? security : null);
                return true;
            }

            modelAttempted = true;
            var metadata = await services.GetRequiredService<DeepSeekSummaryClient>()
                .GenerateAsync(text, callContext, cancellationToken, rawScan,
                    requireExplicitClearance: needsReview);
            var modelSecurity = IndexWorkerPolicy.RetainKnownHighRisk(metadata.Security, security.RiskLevel,
                security.Categories.ToArray(), security.SerializeFindingsJson());
            var modelTags = ContentSecurityScanner.ApplySecurityTags(metadata.Tags, modelSecurity);
            var completedAt = clock.GetUtcNow();
            var completed = await ApplyAssessmentAsync(modelSecurity, persist: modelSecurity.IsHighRisk, () =>
                jobRow.ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.GeneratedReleaseId, job.TargetReleaseId)
                    .SetProperty(x => x.Summary, metadata.Summary)
                    .SetProperty(x => x.Tags, modelTags)
                    .SetProperty(x => x.Model, metadata.Model)
                    .SetProperty(x => x.SystemFingerprint, metadata.SystemFingerprint)
                    .SetProperty(x => x.PolicyVersion, SiteSearchProjection.CurrentPolicyVersion)
                    .SetProperty(x => x.SecurityRiskLevel, modelSecurity.RiskLevel)
                    .SetProperty(x => x.SecurityCategories, modelSecurity.Categories.ToArray())
                    .SetProperty(x => x.SecurityFindingsJson, modelSecurity.SerializeFindingsJson())
                    .SetProperty(x => x.SecurityScannedAt, completedAt)
                    .SetProperty(x => x.State, FileIndexState.Complete)
                    .SetProperty(x => x.LeaseId, (Guid?)null)
                    .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                    .SetProperty(x => x.LastErrorCode, (string?)null)
                    .SetProperty(x => x.UpdatedAt, completedAt), cancellationToken));
            await Finish(completed == 1 ? IndexRunOutcome.Succeeded : IndexRunOutcome.Superseded,
                model: metadata.Model, usage: metadata.Usage, security: modelSecurity);
            if (completed == 1 && modelSecurity.IsHighRisk
                && (!deterministic.IsHighRisk || modelSecurity.Findings.Any(finding => finding.Source != "rule")))
            {
                logger.LogWarning(
                    "High-risk content detected in site {SiteId} ({SiteTitle}): categories={Categories}, findings={Count}",
                    site.Id, site.Title, string.Join(",", modelSecurity.Categories), modelSecurity.Findings.Count);
                await FileIndexWorker.RecordSecurityAlertAsync(services, "site", site.Id, site.Title, run!.Id, completedAt, modelSecurity);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            var errorCode = IndexWorkerPolicy.ClassifyError(exception);
            var dsException = exception as DeepSeekSummaryException;
            logger.LogWarning(
                "Site index attempt {Attempt}/{MaxAttempts} failed for {SiteId}: {ErrorCode} ({ExceptionType}: {Reason})",
                nextAttempt, maxAttempts, job.SiteId, errorCode, exception.GetType().Name, exception.Message);
            var delaySeconds = IndexWorkerPolicy.RetryDelaySeconds(nextAttempt);
            var failedAt = clock.GetUtcNow();
            var exhausted = nextAttempt >= maxAttempts;
            var riskTags = scanWithoutModel is { IsHighRisk: true } assessment
                ? ContentSecurityScanner.ApplySecurityTags([], assessment)
                : job.SecurityRiskLevel == ContentSecurityScanner.RiskHigh
                    ? job.Tags.Where(ContentSecurityScanner.IsHighRiskTag).ToArray() : [];
            await db.SiteSearchProjections.Where(x => x.SiteId == job.SiteId
                    && x.TargetReleaseId == job.TargetReleaseId && x.LeaseId == leaseId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.State, exhausted ? FileIndexState.Complete : FileIndexState.Pending)
                    .SetProperty(x => x.LeaseId, (Guid?)null)
                    .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                    .SetProperty(x => x.PolicyVersion, exhausted ? SiteSearchProjection.CurrentPolicyVersion : job.PolicyVersion)
                    .SetProperty(x => x.GeneratedReleaseId, x => exhausted ? null : x.GeneratedReleaseId)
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
            await FileIndexWorker.RecordDiagnosticAsync(services, "site_index_worker", "site", job.SiteId,
                run!.Id, nextAttempt, maxAttempts, exhausted, now, failedAt, errorCode, exception);
        }
        return true;

        async Task<int> ApplyAssessmentAsync(ContentSecurityAssessment assessment, bool persist, Func<Task<int>> updateProjection)
        {
            if (!persist) return await updateProjection();
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            // Match the restore and delete lock order: site, projection, release.
            var active = await db.Database.SqlQuery<Guid>($"""
                SELECT "Id" AS "Value" FROM sites
                WHERE "Id" = {job.SiteId} AND "CurrentReleaseId" = {job.TargetReleaseId}
                FOR UPDATE
                """).ToListAsync(cancellationToken);
            if (active.Count == 0 || await updateProjection() == 0) return 0;
            await db.SiteReleases.Where(row => row.Id == job.TargetReleaseId && row.SiteId == job.SiteId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.SecurityRiskLevel, assessment.RiskLevel)
                    .SetProperty(row => row.SecurityCategories, assessment.Categories.ToArray())
                    .SetProperty(row => row.SecurityFindingsJson, assessment.IsHighRisk ? assessment.SerializeFindingsJson() : null)
                    .SetProperty(row => row.SecurityTags, ContentSecurityScanner.ApplySecurityTags([], assessment)), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return 1;
        }
    }
}
