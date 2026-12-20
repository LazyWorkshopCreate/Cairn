using Cairn.Server.Audit;
using Cairn.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Indexing;

public static class IndexRunRecorder
{
    public static async Task<int> ExpireAsync(CairnDbContext db, string resourceType,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var changed = await db.IndexRuns.Where(x => x.ResourceType == resourceType && x.Outcome == IndexRunOutcome.Running
                && x.StartedAt < now.AddMinutes(-3))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Outcome, IndexRunOutcome.Interrupted)
                .SetProperty(x => x.FinishedAt, now)
                .SetProperty(x => x.ErrorCode, "lease_expired"), cancellationToken);
        if (changed > 0) await CompleteExpiredAuditAsync(db, resourceType, now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return changed;
    }

    public static async Task<IndexRun> StartAsync(CairnDbContext db, string resourceType,
        Guid resourceId, Guid versionId, int attempt, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var expired = await db.IndexRuns.Where(x => x.ResourceType == resourceType && x.ResourceId == resourceId
                && x.Outcome == IndexRunOutcome.Running)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Outcome, IndexRunOutcome.Interrupted)
                .SetProperty(x => x.FinishedAt, now)
                .SetProperty(x => x.ErrorCode, "lease_expired"), cancellationToken);
        if (expired > 0) await CompleteExpiredAuditAsync(db, resourceType, now, cancellationToken);
        var name = resourceType == "file"
            ? await db.FileNodes.Where(x => x.Id == resourceId).Select(x => x.Name)
                .SingleOrDefaultAsync(cancellationToken)
            : await db.Sites.Where(x => x.Id == resourceId).Select(x => x.Title)
                .SingleOrDefaultAsync(cancellationToken);
        var run = new IndexRun
        {
            ResourceType = resourceType, ResourceId = resourceId,
            ResourceName = name ?? resourceId.ToString("N"), TargetVersionId = versionId,
            Attempt = attempt, Outcome = IndexRunOutcome.Running, StartedAt = now
        };
        db.IndexRuns.Add(run);
        db.AuditEvents.Add(WorkerAudit.Start(run.Id, "index/" + resourceType,
            resourceType == "file" ? "document" : "site", resourceId, now));
        await db.SaveChangesAsync(cancellationToken);
        return run;
    }

    public static async Task FinishAsync(CairnDbContext db, IndexRun run, IndexRunOutcome outcome,
        DateTimeOffset now, string? model, TokenUsage? usage, string? errorCode,
        CancellationToken cancellationToken, ContentSecurityAssessment? security = null)
    {
        var duration = (int)Math.Clamp((now - run.StartedAt).TotalMilliseconds, 0, int.MaxValue);
        var riskLevel = security?.RiskLevel;
        var categories = security is null ? Array.Empty<string>() : security.Categories.ToArray();
        var findingsJson = security?.SerializeFindingsJson();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var changed = await db.IndexRuns.Where(x => x.Id == run.Id && x.Outcome == IndexRunOutcome.Running)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Outcome, outcome)
                .SetProperty(x => x.FinishedAt, now)
                .SetProperty(x => x.DurationMs, duration)
                .SetProperty(x => x.Model, model)
                .SetProperty(x => x.PromptTokens, usage == null ? null : usage.PromptTokens)
                .SetProperty(x => x.PromptCacheHitTokens, usage?.PromptCacheHitTokens)
                .SetProperty(x => x.PromptCacheMissTokens, usage?.PromptCacheMissTokens)
                .SetProperty(x => x.CompletionTokens, usage == null ? null : usage.CompletionTokens)
                .SetProperty(x => x.TotalTokens, usage == null ? null : usage.TotalTokens)
                .SetProperty(x => x.ErrorCode, errorCode)
                .SetProperty(x => x.SecurityRiskLevel, riskLevel)
                .SetProperty(x => x.SecurityCategories, categories)
                .SetProperty(x => x.SecurityFindingsJson, findingsJson), cancellationToken);
        if (changed != 1) return;
        var (status, state) = outcome switch
        {
            IndexRunOutcome.Interrupted => (499, "interrupted"),
            IndexRunOutcome.Failed => (503, "failed"),
            IndexRunOutcome.Succeeded => (200, "allowed"),
            _ => (200, "skipped")
        };
        await WorkerAudit.CompleteAsync(db, run.Id, status, state, now, cancellationToken, errorCode);
        await transaction.CommitAsync(cancellationToken);
    }

    private static Task CompleteExpiredAuditAsync(CairnDbContext db, string resourceType, DateTimeOffset now,
        CancellationToken ct)
    {
        var expired = db.IndexRuns.Where(x => x.ResourceType == resourceType
            && x.Outcome == IndexRunOutcome.Interrupted && x.FinishedAt == now).Select(x => x.Id);
        return db.AuditEvents.Where(x => x.CompletedAt == null && expired.Contains(x.Id))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Outcome, "interrupted")
                .SetProperty(x => x.StatusCode, 499)
                .SetProperty(x => x.ReasonCode, "lease_expired")
                .SetProperty(x => x.CompletedAt, now), ct);
    }
}
