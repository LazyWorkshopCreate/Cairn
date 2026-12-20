using Cairn.Server.Data;
using Cairn.Server.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Diagnostics;

[ApiController]
[Authorize]
[Route("v1/admin/diagnostics")]
public sealed class AdminDiagnosticsController(
    CairnDbContext db,
    DiagnosticFileWriter fileWriter,
    TimeProvider clock) : ControllerBase
{
    [HttpGet]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> List(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] DateTimeOffset? from = null,
        [FromQuery] DateTimeOffset? to = null,
        [FromQuery] string? channel = null,
        [FromQuery] string? severity = null,
        [FromQuery] int? statusClass = null,
        [FromQuery] string? errorCode = null,
        [FromQuery] string? keyword = null,
        CancellationToken cancellationToken = default)
    {
        channel = channel?.Trim().ToLowerInvariant();
        severity = severity?.Trim().ToLowerInvariant();
        errorCode = errorCode?.Trim();
        keyword = keyword?.Trim();

        if (page is < 1 or > 100_000
            || pageSize is < 1 or > 100
            || (from is not null && to is not null && from >= to)
            || channel is not null and not ("cli" or "mcp" or "desktop" or "web" or "worker" or "anonymous")
            || severity is not null and not ("warning" or "error")
            || statusClass is not null and not (4 or 5)
            || errorCode?.Length > 100
            || keyword?.Length > 100)
        {
            return BadRequest();
        }

        var query = db.DiagnosticLogs.AsNoTracking();
        if (from is not null) query = query.Where(x => x.OccurredAt >= from);
        if (to is not null) query = query.Where(x => x.OccurredAt < to);
        if (!string.IsNullOrEmpty(channel)) query = query.Where(x => x.SourceChannel == channel);
        if (!string.IsNullOrEmpty(severity)) query = query.Where(x => x.Severity == severity);
        if (statusClass is not null)
        {
            var min = statusClass.Value * 100;
            query = query.Where(x => x.StatusCode >= min && x.StatusCode < min + 100);
        }
        if (!string.IsNullOrEmpty(errorCode))
            query = query.Where(x => x.ErrorCode == errorCode);
        if (!string.IsNullOrEmpty(keyword))
        {
            var s = keyword.ToLowerInvariant();
            query = query.Where(x =>
                x.Path.ToLower().Contains(s)
                || x.TraceId.ToLower().Contains(s)
                || (x.ClientCommand != null && x.ClientCommand.ToLower().Contains(s))
                || (x.ErrorCode != null && x.ErrorCode.ToLower().Contains(s))
                || (x.ErrorMessage != null && x.ErrorMessage.ToLower().Contains(s))
                || (x.ClientRequestId != null && x.ClientRequestId.ToLower().Contains(s)));
        }

        var total = await query.CountAsync(cancellationToken);
        var rows = await query
            .OrderByDescending(x => x.OccurredAt)
            .ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(x => new
            {
                x.Id,
                x.OccurredAt,
                x.Severity,
                x.SourceChannel,
                x.ClientCommand,
                x.ClientVersion,
                x.ActorUserId,
                x.AuthMethod,
                x.HttpMethod,
                x.Path,
                x.StatusCode,
                x.DurationMs,
                x.ErrorCode,
                x.ErrorMessage,
                x.TraceId,
                x.ClientRequestId,
                hasException = x.ExceptionType != null
            })
            .ToListAsync(cancellationToken);

        var actorIds = rows.Where(r => r.ActorUserId.HasValue).Select(r => r.ActorUserId!.Value).Distinct().ToArray();
        var actors = actorIds.Length == 0
            ? new Dictionary<Guid, string>()
            : await db.Owners.WithDisplayNames()
                .Where(u => actorIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => u.DisplayName, cancellationToken);

        var records = rows.Select(r => new
        {
            r.Id,
            r.OccurredAt,
            r.Severity,
            r.SourceChannel,
            r.ClientCommand,
            r.ClientVersion,
            r.ActorUserId,
            actorDisplayName = r.ActorUserId is Guid uid ? actors.GetValueOrDefault(uid, UserDisplayNames.Unknown) : null,
            r.AuthMethod,
            r.HttpMethod,
            r.Path,
            r.StatusCode,
            r.DurationMs,
            r.ErrorCode,
            r.ErrorMessage,
            r.TraceId,
            r.ClientRequestId,
            r.hasException
        }).ToArray();

        Response.Headers.CacheControl = "no-store";
        return Ok(new { total, page, pageSize, records });
    }

    [HttpGet("{id:guid}")]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> Detail(Guid id, CancellationToken cancellationToken = default)
    {
        var item = await db.DiagnosticLogs.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (item is null) return NotFound();

        string? actorName = null;
        if (item.ActorUserId is Guid uid)
        {
            actorName = await db.Owners.WithDisplayNames()
                .Where(u => u.Id == uid)
                .Select(u => u.DisplayName)
                .SingleOrDefaultAsync(cancellationToken);
        }

        Response.Headers.CacheControl = "no-store";
        return Ok(new
        {
            item.Id,
            item.OccurredAt,
            item.Severity,
            item.SourceChannel,
            item.ClientCommand,
            item.ClientVersion,
            item.ActorUserId,
            actorDisplayName = actorName,
            item.AuthMethod,
            item.ClientId,
            item.RemoteIp,
            item.TraceId,
            item.ClientRequestId,
            item.HttpMethod,
            item.Path,
            item.QueryString,
            item.StatusCode,
            item.DurationMs,
            item.ErrorCode,
            item.ErrorMessage,
            item.RequestHeadersJson,
            item.RequestBodyExcerpt,
            item.ResponseBodyExcerpt,
            item.ExceptionType,
            item.ExceptionStackExcerpt
        });
    }

    [HttpGet("summary")]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> Summary([FromQuery] int days = 7, CancellationToken cancellationToken = default)
    {
        if (days is < 1 or > 90) return BadRequest();
        var since = clock.GetUtcNow().AddDays(-days);
        var query = db.DiagnosticLogs.AsNoTracking().Where(x => x.OccurredAt >= since);

        var total = await query.CountAsync(cancellationToken);
        var errorCount = await query.CountAsync(x => x.Severity == "error", cancellationToken);
        var cliCount = await query.CountAsync(x => x.SourceChannel == "cli", cancellationToken);

        var byChannel = await query
            .GroupBy(x => x.SourceChannel)
            .Select(g => new { channel = g.Key, count = g.Count() })
            .OrderByDescending(x => x.count)
            .ToListAsync(cancellationToken);

        var byStatus = await query
            .GroupBy(x => x.StatusCode)
            .Select(g => new { statusCode = g.Key, count = g.Count() })
            .OrderByDescending(x => x.count)
            .Take(10)
            .ToListAsync(cancellationToken);

        var topErrorCodes = await query
            .Where(x => x.ErrorCode != null)
            .GroupBy(x => x.ErrorCode!)
            .Select(g => new { errorCode = g.Key, count = g.Count() })
            .OrderByDescending(x => x.count)
            .Take(10)
            .ToListAsync(cancellationToken);

        var topCommands = await query
            .Where(x => x.ClientCommand != null)
            .GroupBy(x => x.ClientCommand!)
            .Select(g => new { command = g.Key, count = g.Count() })
            .OrderByDescending(x => x.count)
            .Take(10)
            .ToListAsync(cancellationToken);

        var topPaths = await query
            .GroupBy(x => new { x.HttpMethod, x.Path })
            .Select(g => new { method = g.Key.HttpMethod, path = g.Key.Path, count = g.Count() })
            .OrderByDescending(x => x.count)
            .Take(10)
            .ToListAsync(cancellationToken);

        var storage = fileWriter.InspectStorage();
        Response.Headers.CacheControl = "no-store";
        return Ok(new
        {
            days,
            since,
            total,
            errorCount,
            warningCount = total - errorCount,
            cliCount,
            byChannel,
            byStatus,
            topErrorCodes,
            topCommands,
            topPaths,
            localFiles = new
            {
                activeFiles = storage.ActiveFiles,
                compressedFiles = storage.CompressedFiles,
                totalBytes = storage.TotalBytes
            }
        });
    }
}
