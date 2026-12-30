using Cairn.Server.Data;
using Cairn.Server.Diagnostics;
using Cairn.Server.Files;
using Cairn.Server.Hosting;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Indexing;

/// <summary>
/// Slow Lane worker for static sites: runs DeepSeek summary/tag generation and deep security verification
/// behind DeepSeekRateGate. LLM failures, 429 cooldowns, or PolicyVersion upgrades never clear the previous safe summary.
/// </summary>
public sealed class SiteEnrichmentWorker(
    IServiceScopeFactory scopes,
    LocalIndexWakeupBus wakeupBus,
    IConfiguration configuration,
    ILogger<SiteEnrichmentWorker> logger,
    TimeProvider clock,
    WriteFreeze freeze,
    DeepSeekRateGate? rateGate = null,
    ISearchTokenizer? tokenizer = null) : BackgroundService
{
    public const int DefaultMaxConcurrency = 1;
    public const int MinConcurrency = 1;
    public const int MaxAllowedConcurrency = 2;

    internal Func<string, bool>? SimulateScanTimeoutForTests { get; set; }

    internal static int ResolveMaxConcurrency(IConfiguration configuration) =>
        Math.Clamp(
            configuration.GetValue("Indexing:SiteEnrichmentConcurrency", DefaultMaxConcurrency),
            MinConcurrency,
            MaxAllowedConcurrency);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        ConcurrentWorkerLoop.RunAsync(
            nameof(SiteEnrichmentWorker),
            IndexWakeupLane.SiteSlow,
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

    private sealed record ClaimedSiteEnrichmentJob(
        SiteSearchProjection Job,
        Guid LeaseId,
        int NextAttempt,
        DateTimeOffset StartedAt);

    private async Task<ClaimedSiteEnrichmentJob?> TryClaimAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        if (rateGate?.GetCooldownRemaining() is { } cooldown && cooldown > TimeSpan.Zero)
            return null;

        var db = services.GetRequiredService<CairnDbContext>();
        var config = services.GetRequiredService<IConfiguration>();
        var searchDocs = services.GetService<SearchDocumentWriter>()
            ?? new SearchDocumentWriter(db, tokenizer ?? CjkBigramSearchTokenizer.Default);
        var maxAttempts = IndexWorkerPolicy.GetMaxAttempts(config);
        var now = clock.GetUtcNow();
        await IndexRunRecorder.ExpireAsync(db, "site", now, cancellationToken);
        var policyVersion = SiteSearchProjection.CurrentPolicyVersion;

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE site_search_projections
            SET "EnrichmentState" = 2, "EnrichmentLeaseId" = NULL, "EnrichmentLeaseUntil" = NULL,
                "EnrichmentErrorCode" = coalesce("EnrichmentErrorCode", 'index_retry_limit'),
                "State" = 2, "LeaseId" = NULL, "LeaseUntil" = NULL,
                "PolicyVersion" = CASE
                    WHEN "LexicalReleaseId" = "TargetReleaseId" AND "SecurityScannedAt" IS NOT NULL
                    THEN {policyVersion}
                    ELSE "PolicyVersion"
                END,
                "LastErrorCode" = coalesce("LastErrorCode", 'index_retry_limit'),
                "NeedsBackfill" = false, "UpdatedAt" = {now}
            WHERE "LexicalState" = 2
                AND "LexicalReleaseId" = "TargetReleaseId"
                AND "LexicalPolicyVersion" = {policyVersion}
                AND ("SecurityScannedAt" IS NOT NULL OR "LexicalErrorCode" IS NULL)
                AND "EnrichmentState" IN (0, 1)
                AND ("EnrichmentState" = 0 OR "EnrichmentLeaseUntil" <= {now})
                AND "EnrichmentAttempts" >= {maxAttempts}
            """, cancellationToken);

        var leaseId = Guid.NewGuid();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var job = (await db.SiteSearchProjections.FromSqlInterpolated($"""
            SELECT * FROM site_search_projections
            WHERE "LexicalState" = 2
                AND "LexicalReleaseId" = "TargetReleaseId"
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
        await db.SiteSearchProjections.Where(x => x.SiteId == job.SiteId)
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
        return new ClaimedSiteEnrichmentJob(job, leaseId, nextAttempt, now);
    }

    private async Task ExecuteClaimedAsync(
        IServiceProvider services,
        ClaimedSiteEnrichmentJob claimed,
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
        var limits = SiteLexicalIndexWorker.SiteChunkingLimits.Resolve(config);
        var policyVersion = SiteSearchProjection.CurrentPolicyVersion;

        var run = await IndexRunRecorder.StartAsync(db, "site", job.SiteId,
            job.TargetReleaseId, nextAttempt, startedAt, cancellationToken);
        Task Finish(IndexRunOutcome outcome, string? errorCode = null, string? model = null,
            TokenUsage? usage = null, ContentSecurityAssessment? security = null) =>
            IndexRunRecorder.FinishAsync(db, run, outcome, clock.GetUtcNow(), model, usage, errorCode, cancellationToken, security);

        using var admission = Vault.SummaryAdmission.For(services, true, job.SiteId, job.TargetReleaseId, leaseId);
        var modelAttempted = false;
        var currentDeterministicScanComplete = job.LexicalReleaseId == job.TargetReleaseId
            && job.LexicalPolicyVersion == policyVersion
            && job.SecurityScannedAt is not null;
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
                await db.SiteSearchProjections.Where(x => x.SiteId == job.SiteId
                        && x.TargetReleaseId == job.TargetReleaseId && x.EnrichmentLeaseId == leaseId)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.EnrichmentState, EnrichmentState.Skipped)
                        .SetProperty(x => x.EnrichmentLeaseId, (Guid?)null)
                        .SetProperty(x => x.EnrichmentLeaseUntil, (DateTimeOffset?)null)
                        .SetProperty(x => x.EnrichmentErrorCode, "stale_site")
                        .SetProperty(x => x.State, FileIndexState.Complete)
                        .SetProperty(x => x.LeaseId, (Guid?)null)
                        .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                        .SetProperty(x => x.PolicyVersion, policyVersion)
                        .SetProperty(x => x.LastErrorCode, "stale_site")
                        .SetProperty(x => x.UpdatedAt, clock.GetUtcNow()), cancellationToken);
                await Finish(IndexRunOutcome.Skipped, "stale_site");
                return;
            }

            var jobRow = db.SiteSearchProjections.Where(x => x.SiteId == job.SiteId
                && x.TargetReleaseId == job.TargetReleaseId && x.EnrichmentLeaseId == leaseId);

            if (!await Vault.SummaryAdmission.EligibleAsync(services, job.SiteId, job.TargetReleaseId, cancellationToken))
            {
                await services.GetRequiredService<ModelCallAttemptRecorder>().SkipAsync(
                    ModelCallContext.ForIndexRun(run.Id), "deepseek",
                    DeepSeekSummaryClient.RequestedModel, "model_not_configured", cancellationToken);
                var hasCurrentScan = job.LexicalReleaseId == job.TargetReleaseId && job.SecurityScannedAt is not null;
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
                    .SetProperty(x => x.UpdatedAt, clock.GetUtcNow()), cancellationToken);
                await Finish(skipped == 1 ? IndexRunOutcome.Skipped : IndexRunOutcome.Superseded,
                    skipped == 1 ? "model_not_configured" : null);
                return;
            }

            // Skip re-reading/re-parsing all site HTML blobs when Fast Lane already completed the
            // current-release deterministic scan with ExtractedText and no pending suspicious review.
            RawSecurityScanResult rawScan;
            string text;
            int suspiciousSignalCount;
            IReadOnlyList<SiteSearchChunkMaintenance.SitePageChunk>? snapshotChunks = null;
            if (job.LexicalState == LexicalIndexState.Complete
                && job.LexicalReleaseId == job.TargetReleaseId
                && job.LexicalPolicyVersion == policyVersion
                && job.SecurityScannedAt is not null
                && job.ExtractedText is not null)
            {
                rawScan = RawSecurityScanResult.Empty;
                text = job.ExtractedText;
                suspiciousSignalCount = 0;
            }
            else
            {
                var htmlAssets = await db.SiteAssets.AsNoTracking()
                    .Where(x => x.SiteReleaseId == job.TargetReleaseId && x.ContentType.StartsWith("text/html"))
                    .OrderBy(x => x.Path)
                    .Select(x => new SiteLexicalIndexWorker.SiteHtmlAsset(x.Path, x.BlobKey))
                    .ToListAsync(cancellationToken);
                var blobs = services.GetRequiredService<IImmutableBlobStore>();
                var snapshot = await SiteLexicalIndexWorker.ScanAndExtractSiteAsync(
                    blobs, htmlAssets, limits, SimulateScanTimeoutForTests, cancellationToken);
                rawScan = snapshot.RawScan;
                currentDeterministicScanComplete = rawScan.IsComplete;
                text = job.ExtractedText ?? snapshot.ExtractedText;
                suspiciousSignalCount = snapshot.SuspiciousSignalCount;
                snapshotChunks = snapshot.Chunks;
            }

            var deterministic = rawScan.ToDeterministicAssessment();
            var security = IndexWorkerPolicy.RetainKnownHighRisk(deterministic,
                job.SecurityRiskLevel, job.SecurityCategories, job.SecurityFindingsJson);
            security = IndexWorkerPolicy.RetainKnownHighRisk(security,
                site.SecurityRiskLevel, site.SecurityCategories, site.SecurityFindingsJson);
            scanWithoutModel = security;

            var needsReview = !security.IsHighRisk && rawScan.HasSignals;
            var reviewFits = suspiciousSignalCount <= RawSecurityScanResult.MaxPromptHints;
            if (!rawScan.IsComplete || (needsReview && !reviewFits) || string.IsNullOrWhiteSpace(text))
            {
                var skipCode = !rawScan.IsComplete ? "security_scan_incomplete"
                    : needsReview && !reviewFits ? "security_scan_unresolved"
                    : security.IsHighRisk ? null : "empty_text";
                var doneAt = clock.GetUtcNow();
                DateTimeOffset? completedScan = skipCode is "security_scan_incomplete" or "security_scan_unresolved"
                    ? null : doneAt;
                await using (var skipTx = await db.Database.BeginTransactionAsync(cancellationToken))
                {
                    await SiteLexicalIndexWorker.LockSiteAsync(db, job.SiteId, cancellationToken);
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
                    if (updated == 1 && (completedScan is null || security.IsHighRisk))
                    {
                        await SiteSearchChunkMaintenance.DeleteSiteAsync(db, job.SiteId, cancellationToken);
                        await searchDocs.RefreshSiteLexicalAsync(
                            job.SiteId, job.TargetReleaseId, extractedText: null,
                            securityRiskLevel: security.RiskLevel, lexicalChunksVerified: false, cancellationToken);
                    }
                    await skipTx.CommitAsync(cancellationToken);
                }
                await Finish(completedScan is null ? IndexRunOutcome.Failed : IndexRunOutcome.Skipped, skipCode, security: security);
                return;
            }

            if (admission?.Managed == true && (security.IsHighRisk || rawScan.HasSignals || !rawScan.IsComplete))
                throw new Vault.SummaryDenied();
            modelAttempted = true;
            var metadata = await services.GetRequiredService<DeepSeekSummaryClient>()
                .GenerateAsync(text, ModelCallContext.ForIndexRun(run.Id), cancellationToken, rawScan,
                    requireExplicitClearance: needsReview || security.IsHighRisk, admission: admission);
            var modelSecurity = IndexWorkerPolicy.RetainKnownHighRisk(metadata.Security, security.RiskLevel,
                security.Categories.ToArray(), security.SerializeFindingsJson());
            var modelTags = ContentSecurityScanner.ApplySecurityTags(metadata.Tags, modelSecurity);
            var completedAt = clock.GetUtcNow();

            if (!modelSecurity.IsHighRisk && snapshotChunks is null
                && !await db.SiteSearchChunks.AnyAsync(c => c.SiteId == job.SiteId && c.ReleaseId == job.TargetReleaseId, cancellationToken))
            {
                var htmlAssets = await db.SiteAssets.AsNoTracking()
                    .Where(x => x.SiteReleaseId == job.TargetReleaseId && x.ContentType.StartsWith("text/html"))
                    .OrderBy(x => x.Path)
                    .Select(x => new SiteLexicalIndexWorker.SiteHtmlAsset(x.Path, x.BlobKey))
                    .ToListAsync(cancellationToken);
                var blobs = services.GetRequiredService<IImmutableBlobStore>();
                var rescan = await SiteLexicalIndexWorker.ScanAndExtractSiteAsync(
                    blobs, htmlAssets, limits, SimulateScanTimeoutForTests, cancellationToken);

                if (!rescan.RawScan.IsComplete)
                {
                    await using (var incompleteTx = await db.Database.BeginTransactionAsync(cancellationToken))
                    {
                        await SiteLexicalIndexWorker.LockSiteAsync(db, job.SiteId, cancellationToken);
                        var updated = await jobRow.ExecuteUpdateAsync(setters => setters
                            .SetProperty(x => x.EnrichmentState, EnrichmentState.Skipped)
                            .SetProperty(x => x.EnrichmentLeaseId, (Guid?)null)
                            .SetProperty(x => x.EnrichmentLeaseUntil, (DateTimeOffset?)null)
                            .SetProperty(x => x.EnrichmentErrorCode, "security_scan_incomplete")
                            .SetProperty(x => x.LexicalPolicyVersion, (string?)null)
                            .SetProperty(x => x.SecurityScannedAt, (DateTimeOffset?)null)
                            .SetProperty(x => x.State, FileIndexState.Complete)
                            .SetProperty(x => x.LeaseId, (Guid?)null)
                            .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                            .SetProperty(x => x.LastErrorCode, "security_scan_incomplete")
                            .SetProperty(x => x.UpdatedAt, completedAt), cancellationToken);
                        if (updated == 1)
                        {
                            await SiteSearchChunkMaintenance.DeleteSiteAsync(db, job.SiteId, cancellationToken);
                            await searchDocs.RefreshSiteLexicalAsync(
                                job.SiteId, job.TargetReleaseId, extractedText: null,
                                securityRiskLevel: job.SecurityRiskLevel, lexicalChunksVerified: false, cancellationToken);
                        }
                        if (updated == 1 && admission != null) await admission.BeforeCommitAsync(cancellationToken);
                        await incompleteTx.CommitAsync(cancellationToken);
                    }
                    await Finish(IndexRunOutcome.Failed, "security_scan_incomplete",
                        model: metadata.Model, usage: metadata.Usage, security: null);
                    return;
                }

                var rescanDeterministic = rescan.RawScan.ToDeterministicAssessment();
                modelSecurity = IndexWorkerPolicy.RetainKnownHighRisk(
                    modelSecurity,
                    rescanDeterministic.RiskLevel,
                    rescanDeterministic.Categories.ToArray(),
                    rescanDeterministic.SerializeFindingsJson());
                modelTags = ContentSecurityScanner.ApplySecurityTags(metadata.Tags, modelSecurity);

                if (!modelSecurity.IsHighRisk && rescan.RawScan.HasSignals)
                {
                    await using (var unresolvedTx = await db.Database.BeginTransactionAsync(cancellationToken))
                    {
                        await SiteLexicalIndexWorker.LockSiteAsync(db, job.SiteId, cancellationToken);
                        var updated = await jobRow.ExecuteUpdateAsync(setters => setters
                            .SetProperty(x => x.EnrichmentState, EnrichmentState.Skipped)
                            .SetProperty(x => x.EnrichmentLeaseId, (Guid?)null)
                            .SetProperty(x => x.EnrichmentLeaseUntil, (DateTimeOffset?)null)
                            .SetProperty(x => x.EnrichmentErrorCode, "security_scan_unresolved")
                            .SetProperty(x => x.LexicalPolicyVersion, (string?)null)
                            .SetProperty(x => x.SecurityScannedAt, (DateTimeOffset?)null)
                            .SetProperty(x => x.State, FileIndexState.Complete)
                            .SetProperty(x => x.LeaseId, (Guid?)null)
                            .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null)
                            .SetProperty(x => x.LastErrorCode, "security_scan_unresolved")
                            .SetProperty(x => x.UpdatedAt, completedAt), cancellationToken);
                        if (updated == 1)
                        {
                            await SiteSearchChunkMaintenance.DeleteSiteAsync(db, job.SiteId, cancellationToken);
                            await searchDocs.RefreshSiteLexicalAsync(
                                job.SiteId, job.TargetReleaseId, extractedText: null,
                                securityRiskLevel: modelSecurity.RiskLevel, lexicalChunksVerified: false, cancellationToken);
                        }
                        if (updated == 1 && admission != null) await admission.BeforeCommitAsync(cancellationToken);
                        await unresolvedTx.CommitAsync(cancellationToken);
                    }
                    await Finish(IndexRunOutcome.Failed, "security_scan_unresolved",
                        model: metadata.Model, usage: metadata.Usage, security: null);
                    return;
                }

                snapshotChunks = rescan.Chunks;
            }

            var clearForHighRisk = modelSecurity.IsHighRisk;
            var highRiskOnlyTags = clearForHighRisk ? ContentSecurityScanner.ApplySecurityTags([], modelSecurity) : modelTags;
            var completed = await SiteLexicalIndexWorker.ApplySiteCommitAsync(
                db, job.SiteId, job.TargetReleaseId, modelSecurity,
                persistReleaseAssessment: clearForHighRisk, cancellationToken, () =>
                    jobRow.ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.GeneratedReleaseId, clearForHighRisk ? (Guid?)null : job.TargetReleaseId)
                        .SetProperty(x => x.Summary, clearForHighRisk ? null : metadata.Summary)
                        .SetProperty(x => x.Tags, clearForHighRisk ? highRiskOnlyTags : modelTags)
                        .SetProperty(x => x.Model, clearForHighRisk ? null : metadata.Model)
                        .SetProperty(x => x.SystemFingerprint, clearForHighRisk ? null : metadata.SystemFingerprint)
                        .SetProperty(x => x.PolicyVersion, policyVersion)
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
                        .SetProperty(x => x.UpdatedAt, completedAt), cancellationToken),
                clearForHighRisk
                    ? () => SiteSearchChunkMaintenance.DeleteSiteAsync(db, job.SiteId, cancellationToken)
                    : snapshotChunks is not null
                        ? () => SiteSearchChunkMaintenance.ReplaceReleaseAsync(
                            db, job.SiteId, job.TargetReleaseId, snapshotChunks, completedAt, cancellationToken, tokenizer)
                        : null,
                () => searchDocs.RefreshSiteEnrichmentAsync(
                    job.SiteId,
                    job.TargetReleaseId,
                    clearForHighRisk ? null : metadata.Summary,
                    clearForHighRisk ? highRiskOnlyTags : modelTags,
                    modelSecurity.RiskLevel,
                    cancellationToken), admission);

            if (completed == 1 && admission != null) await admission.CompleteAsync(cancellationToken);
            await Finish(completed == 1 ? IndexRunOutcome.Succeeded : IndexRunOutcome.Superseded,
                model: metadata.Model, usage: metadata.Usage, security: modelSecurity);
            if (completed == 1 && modelSecurity.IsHighRisk
                && (!deterministic.IsHighRisk || modelSecurity.Findings.Any(finding => finding.Source != "rule")))
            {
                logger.LogWarning(
                    "High-risk content detected in site {SiteId} ({SiteTitle}): categories={Categories}, findings={Count}",
                    site.Id, site.Title, string.Join(",", modelSecurity.Categories), modelSecurity.Findings.Count);
                await FileIndexWorker.RecordSecurityAlertAsync(services, "site", site.Id, site.Title, run.Id, completedAt, modelSecurity);
            }
        }
        catch (Vault.SummaryDenied denied)
        {
            if (!denied.Late)
                await db.SiteSearchProjections.Where(x => x.SiteId == job.SiteId
                    && x.TargetReleaseId == job.TargetReleaseId && x.EnrichmentLeaseId == leaseId)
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
            await db.SiteSearchProjections.Where(x => x.SiteId == job.SiteId
                    && x.TargetReleaseId == job.TargetReleaseId && x.EnrichmentLeaseId == leaseId)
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
                "Site enrichment attempt {Attempt}/{MaxAttempts} failed for {SiteId}: {ErrorCode} ({ExceptionType}: {Reason})",
                nextAttempt, maxAttempts, job.SiteId, errorCode, exception.GetType().Name, exception.Message);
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

            // Never wipe prior safe summary/tags on LLM failure / 429 / PolicyVersion upgrade.
            // Never stamp current PolicyVersion without a verified current deterministic scan.
            await db.SiteSearchProjections.Where(x => x.SiteId == job.SiteId
                    && x.TargetReleaseId == job.TargetReleaseId && x.EnrichmentLeaseId == leaseId)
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
                    .SetProperty(x => x.GeneratedReleaseId, x => clearOnMissingBlob || isHighRisk ? null : x.GeneratedReleaseId)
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
            await FileIndexWorker.RecordDiagnosticAsync(services, "site_enrichment_worker", "site", job.SiteId,
                run.Id, nextAttempt, maxAttempts, exhausted, startedAt, failedAt, errorCode, exception);
        }
    }
}
