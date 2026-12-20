using Cairn.Server.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Indexing;

[ApiController]
[Authorize]
[Route("v1/admin/index-runs")]
public sealed class AdminIndexRunsController(CairnDbContext db) : ControllerBase
{
    [HttpGet]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> List([FromQuery] int page = 1,
        [FromQuery] DateTimeOffset? from = null, [FromQuery] DateTimeOffset? to = null,
        [FromQuery] string? keyword = null, [FromQuery] string? riskLevel = null,
        CancellationToken cancellationToken = default)
    {
        if (page is < 1 or > 100_000) return BadRequest();
        if (from is not null && to is not null && from >= to) return BadRequest();
        keyword = keyword?.Trim();
        if (keyword?.Length > 100) return BadRequest();
        riskLevel = riskLevel?.Trim().ToLowerInvariant();
        if (riskLevel is not (null or "" or "all" or ContentSecurityScanner.RiskHigh or ContentSecurityScanner.RiskNone))
            return BadRequest();

        const int pageSize = 50;
        var query = db.IndexRuns.AsNoTracking();
        if (from is not null) query = query.Where(x => x.StartedAt >= from);
        if (to is not null) query = query.Where(x => x.StartedAt < to);
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var search = keyword.ToLowerInvariant();
            query = query.Where(x => x.ResourceName.ToLower().Contains(search)
                || x.Model != null && x.Model.ToLower().Contains(search)
                || x.ErrorCode != null && x.ErrorCode.ToLower().Contains(search));
        }
        if (riskLevel == ContentSecurityScanner.RiskHigh)
            query = query.Where(x => x.SecurityRiskLevel == ContentSecurityScanner.RiskHigh);
        else if (riskLevel == ContentSecurityScanner.RiskNone)
            query = query.Where(x => x.SecurityRiskLevel == null || x.SecurityRiskLevel == ContentSecurityScanner.RiskNone);

        var stats = await query.GroupBy(_ => 1).Select(group => new
        {
            total = group.Count(),
            succeeded = group.Count(x => x.Outcome == IndexRunOutcome.Succeeded),
            failed = group.Count(x => x.Outcome == IndexRunOutcome.Failed),
            running = group.Count(x => x.Outcome == IndexRunOutcome.Running),
            skipped = group.Count(x => x.Outcome == IndexRunOutcome.Skipped
                || x.Outcome == IndexRunOutcome.Superseded || x.Outcome == IndexRunOutcome.Interrupted),
            highRisk = group.Count(x => x.SecurityRiskLevel == ContentSecurityScanner.RiskHigh),
            promptTokens = group.Sum(x => (long?)(x.PromptTokens ?? 0)) ?? 0,
            promptCacheHitTokens = group.Sum(x => (long?)(x.PromptCacheHitTokens ?? 0)) ?? 0,
            promptCacheMissTokens = group.Sum(x => (long?)(x.PromptCacheMissTokens ?? 0)) ?? 0,
            completionTokens = group.Sum(x => (long?)(x.CompletionTokens ?? 0)) ?? 0,
            totalTokens = group.Sum(x => (long?)(x.TotalTokens ?? 0)) ?? 0,
            unreportedUsage = group.Count(x => x.Model != null && x.TotalTokens == null),
            unreportedCacheBreakdown = group.Count(x => x.PromptTokens != null
                && (x.PromptCacheHitTokens == null || x.PromptCacheMissTokens == null)),
            firstStartedAt = group.Min(x => x.StartedAt)
        }).SingleOrDefaultAsync(cancellationToken);
        var rawRecords = await query
            .OrderByDescending(x => x.StartedAt).ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(x => new { x.Id, x.ResourceType, x.ResourceId, x.ResourceName,
                x.TargetVersionId, x.Attempt, x.Outcome, x.StartedAt, x.FinishedAt, x.DurationMs,
                x.Model, x.PromptTokens, x.PromptCacheHitTokens, x.PromptCacheMissTokens,
                x.CompletionTokens, x.TotalTokens, x.ErrorCode,
                x.SecurityRiskLevel, x.SecurityCategories, x.SecurityFindingsJson })
            .ToListAsync(cancellationToken);
        var records = rawRecords.Select(x => new
        {
            x.Id,
            x.ResourceType,
            x.ResourceId,
            x.ResourceName,
            x.TargetVersionId,
            x.Attempt,
            x.Outcome,
            x.StartedAt,
            x.FinishedAt,
            x.DurationMs,
            x.Model,
            x.PromptTokens,
            x.PromptCacheHitTokens,
            x.PromptCacheMissTokens,
            x.CompletionTokens,
            x.TotalTokens,
            x.ErrorCode,
            securityRiskLevel = x.SecurityRiskLevel ?? ContentSecurityScanner.RiskNone,
            securityCategories = x.SecurityCategories ?? Array.Empty<string>(),
            securityFindings = ContentSecurityAssessment.DeserializeFindings(x.SecurityFindingsJson)
        }).ToList();
        Response.Headers.CacheControl = "no-store";
        return Ok(new { stats = stats ?? (object)new { total = 0, succeeded = 0, failed = 0,
            running = 0, skipped = 0, highRisk = 0, promptTokens = 0L, promptCacheHitTokens = 0L,
            promptCacheMissTokens = 0L, completionTokens = 0L, totalTokens = 0L,
            unreportedUsage = 0, unreportedCacheBreakdown = 0,
            firstStartedAt = (DateTimeOffset?)null },
            page, pageSize, records });
    }
}
