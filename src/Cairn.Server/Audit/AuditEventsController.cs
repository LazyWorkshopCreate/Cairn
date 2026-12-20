using Cairn.Server.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Audit;

[ApiController, Authorize, Route("v1/admin/audit")]
public sealed class AuditEventsController(CairnDbContext db) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(DateTimeOffset? before, int? limit, CancellationToken ct)
    {
        var events = db.AuditEvents.AsNoTracking();
        if (before is { } cursor) events = events.Where(entry => entry.OccurredAt < cursor);
        return Ok(await events.OrderByDescending(entry => entry.OccurredAt).ThenByDescending(entry => entry.Id)
            .Take(Math.Clamp(limit ?? 50, 1, 200)).ToArrayAsync(ct));
    }
}
