using System.Data;
using Cairn.Server.Data;
using Cairn.Server.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Diagnostics;

[ApiController, Authorize]
[Route("v1/admin/model-calls")]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed class AdminModelCallLogsController(CairnDbContext db, ShanghaiBusinessClock clock) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] int page = 1, [FromQuery] DateOnly? from = null,
        [FromQuery] DateOnly? to = null, [FromQuery] string? purpose = null, [FromQuery] string? outcome = null,
        [FromQuery] string? channel = null, [FromQuery] Guid? sourceAppUserId = null, [FromQuery] Guid? agentUserId = null,
        [FromQuery] Guid? onBehalfOfId = null, [FromQuery] string? model = null, [FromQuery] string? provider = null,
        [FromQuery] Guid? invocationId = null, [FromQuery] Guid? indexRunId = null, [FromQuery] string? traceId = null,
        [FromQuery] string? keyword = null, CancellationToken ct = default)
    {
        var through = to ?? clock.Today;
        if (through.DayNumber < 7 || through == DateOnly.MaxValue) return BadRequest();
        var first = from ?? through.AddDays(-6);
        if (page is < 1 or > 100_000 || through.DayNumber - first.DayNumber is < 0 or >= 90 || first == DateOnly.MinValue
            || model?.Length > 120 || provider?.Length > 40 || traceId?.Length > 100 || keyword?.Length > 100
            || purpose is not (null or "agent_plan" or "knowledge_rag" or "support_rag" or "ci_plan" or "ci_enhance"
                or "index_summary_scan" or "voice_asr")
            || outcome is not (null or "running" or "succeeded" or "failed" or "limited" or "timeout" or "canceled"
                or "unknown" or "skipped_before_send")
            || channel is not (null or "worker"))
            return BadRequest();

        var start = ShanghaiBusinessClock.NextBusinessDayAt(first.AddDays(-1));
        var end = ShanghaiBusinessClock.NextBusinessDayAt(through);
        var query = db.ModelCallAttempts.AsNoTracking().Where(row => row.StartedAt >= start && row.StartedAt < end);
        if (purpose is not null) query = query.Where(row => row.CallPurpose == purpose);
        if (outcome is not null) query = query.Where(row => row.Outcome == outcome);
        if (channel is not null) query = query.Where(row => row.Channel == channel);
        if (sourceAppUserId is not null) query = query.Where(row => row.SourceAppUserId == sourceAppUserId);
        if (agentUserId is not null) query = query.Where(row => row.AgentUserId == agentUserId);
        if (onBehalfOfId is not null) query = query.Where(row => row.OnBehalfOfId == onBehalfOfId);
        if (model is not null) query = query.Where(row => row.RequestedModel == model || row.ResponseModel == model);
        if (provider is not null) query = query.Where(row => row.Provider == provider);
        if (invocationId is not null) query = query.Where(row => row.InvocationId == invocationId);
        if (indexRunId is not null) query = query.Where(row => row.IndexRunId == indexRunId);
        if (traceId is not null) query = query.Where(row => row.TraceId == traceId);
        if (keyword?.Trim().ToLowerInvariant() is { Length: > 0 } search)
            query = query.Where(row => row.TraceId != null && row.TraceId.ToLower().Contains(search)
                || row.RequestedModel != null && row.RequestedModel.ToLower().Contains(search)
                || row.ResponseModel != null && row.ResponseModel.ToLower().Contains(search)
                || row.ErrorCode != null && row.ErrorCode.ToLower().Contains(search)
                || row.SourceAppNameSnapshot != null && row.SourceAppNameSnapshot.ToLower().Contains(search)
                || row.AgentNameSnapshot != null && row.AgentNameSnapshot.ToLower().Contains(search)
                || row.OnBehalfOfNameSnapshot != null && row.OnBehalfOfNameSnapshot.ToLower().Contains(search));

        const int pageSize = 50;
        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var totals = await query.GroupBy(_ => 1).Select(group => new
        {
            total = group.Count(),
            succeeded = group.Count(row => row.Outcome == "succeeded"),
            failed = group.Count(row => row.Outcome == "failed"),
            timeout = group.Count(row => row.Outcome == "timeout"),
            canceled = group.Count(row => row.Outcome == "canceled"),
            limited = group.Count(row => row.Outcome == "limited"),
            unknown = group.Count(row => row.Outcome == "unknown"),
            running = group.Count(row => row.Outcome == "running"),
            skippedBeforeSend = group.Count(row => row.Outcome == "skipped_before_send"),
            promptTokens = group.Sum(row => row.UsageSource == "provider_reported" ? (long?)row.PromptTokens : null),
            promptCacheHitTokens = group.Sum(row => row.UsageSource == "provider_reported" ? (long?)row.PromptCacheHitTokens : null),
            promptCacheMissTokens = group.Sum(row => row.UsageSource == "provider_reported" ? (long?)row.PromptCacheMissTokens : null),
            completionTokens = group.Sum(row => row.UsageSource == "provider_reported" ? (long?)row.CompletionTokens : null),
            totalTokens = group.Sum(row => row.UsageSource == "provider_reported" ? (long?)row.TotalTokens : null),
            unreportedUsage = group.Count(row => row.UsageSource == "not_reported"),
            avgDurationMs = group.Average(row => (double?)row.DurationMs),
            firstStartedAt = group.Min(row => row.StartedAt)
        }).SingleOrDefaultAsync(ct);
        var rows = await query.OrderByDescending(row => row.StartedAt).ThenByDescending(row => row.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        await snapshot.CommitAsync(ct);

        var succeeded = totals?.succeeded ?? 0;
        var failed = totals?.failed ?? 0;
        var timeout = totals?.timeout ?? 0;
        var canceled = totals?.canceled ?? 0;
        var limited = totals?.limited ?? 0;
        var unknown = totals?.unknown ?? 0;
        return Ok(new
        {
            page, pageSize, total = totals?.total ?? 0, records = rows.Select(ModelCallLogView.From),
            stats = new
            {
                succeeded, failed, timeout, canceled, limited, unknown, running = totals?.running ?? 0,
                skippedBeforeSend = totals?.skippedBeforeSend ?? 0, outcomeUnknown = unknown,
                confirmedSent = succeeded + failed + limited + timeout + canceled, failedTotal = failed + timeout + canceled,
                promptTokens = totals?.promptTokens ?? 0, promptCacheHitTokens = totals?.promptCacheHitTokens ?? 0,
                promptCacheMissTokens = totals?.promptCacheMissTokens ?? 0, completionTokens = totals?.completionTokens ?? 0,
                totalTokens = totals?.totalTokens ?? 0, unreportedUsage = totals?.unreportedUsage ?? 0,
                avgDurationMs = totals?.avgDurationMs, firstStartedAt = totals?.firstStartedAt
            }
        });
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var row = await db.ModelCallAttempts.AsNoTracking().SingleOrDefaultAsync(item => item.Id == id, ct);
        return row is null ? NotFound() : Ok(ModelCallLogView.From(row));
    }
}
