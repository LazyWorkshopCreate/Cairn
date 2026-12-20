using System.Security.Claims;
using Cairn.Server.Data;
using Cairn.Server.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Archiving;

[ApiController]
[Authorize]
[Route("v1/admin/archives")]
public sealed class AdminLogArchivesController(
    LogArchiveService archiveService,
    CairnDbContext db) : ControllerBase
{
    private Guid ActorId => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    [HttpGet("status")]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> Status(CancellationToken cancellationToken = default)
    {
        Response.Headers.CacheControl = "no-store";
        return Ok(await archiveService.GetStatusAsync(cancellationToken));
    }

    [HttpPut("policy")]
    [BrowserAntiforgery]
    [EnableRateLimiting("admin-write")]
    public async Task<IActionResult> UpdatePolicy(
        [FromBody] UpdateRetentionPolicyRequest request,
        CancellationToken cancellationToken = default)
    {
        var updated = await archiveService.UpdatePolicyAsync(request, ActorId, cancellationToken);
        Response.Headers.CacheControl = "no-store";
        return Ok(new
        {
            updated.Stream,
            updated.Enabled,
            updated.HotRetentionDays,
            updated.ArchiveRetentionDays,
            updated.ScheduleHourShanghai,
            updated.MaxActiveLogFileMb,
            updated.UpdatedAt
        });
    }

    [HttpPost("run")]
    [BrowserAntiforgery]
    [EnableRateLimiting("admin-write")]
    public async Task<IActionResult> Run(
        [FromBody] ArchiveRunRequest? request,
        CancellationToken cancellationToken = default)
    {
        var outcomes = await archiveService.RunAsync(
            request ?? new ArchiveRunRequest(),
            triggerKind: "manual",
            triggeredByUserId: ActorId,
            cancellationToken);
        Response.Headers.CacheControl = "no-store";
        return Ok(new { results = outcomes });
    }

    [HttpGet("batches")]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> Batches(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? stream = null,
        [FromQuery] string? status = null,
        CancellationToken cancellationToken = default)
    {
        stream = stream?.Trim().ToLowerInvariant();
        status = status?.Trim().ToLowerInvariant();
        if (page is < 1 or > 100_000
            || pageSize is < 1 or > 100
            || (stream is not null && !LogStreamNames.IsValid(stream))
            || status is not null and not ("archived" or "expired" or "failed"))
        {
            return BadRequest();
        }

        var query = db.LogArchiveBatches.AsNoTracking();
        if (!string.IsNullOrEmpty(stream)) query = query.Where(x => x.Stream == stream);
        if (!string.IsNullOrEmpty(status)) query = query.Where(x => x.Status == status);

        var total = await query.CountAsync(cancellationToken);
        var records = await query
            .OrderByDescending(x => x.StartedAt)
            .ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(x => new
            {
                x.Id,
                x.Stream,
                x.TriggerKind,
                x.TriggeredByUserId,
                x.Status,
                x.StartedAt,
                x.CompletedAt,
                x.ExpiredAt,
                x.CutoffAt,
                x.MinTimestamp,
                x.MaxTimestamp,
                x.RecordCount,
                x.RawBytes,
                x.CompressedBytes,
                sha256 = x.Sha256 != null ? x.Sha256.Trim() : null,
                x.RelativePath,
                x.ErrorMessage
            })
            .ToListAsync(cancellationToken);

        Response.Headers.CacheControl = "no-store";
        return Ok(new { total, page, pageSize, records });
    }

    [HttpPost("batches/{batchId:guid}/verify")]
    [BrowserAntiforgery]
    [EnableRateLimiting("admin-write")]
    public async Task<IActionResult> Verify(Guid batchId, CancellationToken cancellationToken = default)
    {
        Response.Headers.CacheControl = "no-store";
        return Ok(await archiveService.VerifyBatchAsync(batchId, cancellationToken));
    }

    [HttpGet("batches/{batchId:guid}/download")]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> Download(Guid batchId, CancellationToken cancellationToken = default)
    {
        var (fullPath, fileName) = await archiveService.ResolveDownloadAsync(batchId, cancellationToken);
        Response.Headers.CacheControl = "no-store";
        return PhysicalFile(fullPath, "application/gzip", fileName);
    }
}
