using System.Security.Claims;
using Cairn.Server.Audit;
using Cairn.Server.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Cairn.Server.Indexing;

[ApiController, Authorize, Route("v1/search")]
public sealed class SearchController(CairnDbContext db) : ControllerBase
{
    [HttpGet]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> Search([FromQuery] string? q, [FromQuery] string? type,
        [FromQuery] string? tag, CancellationToken cancellationToken)
    {
        q = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        tag = string.IsNullOrWhiteSpace(tag) ? null : tag.Trim();
        if (q is null && tag is null || q?.Length > 100 || tag?.Length > 40
            || type is not (null or "workspace" or "markdown" or "html" or "image" or "asset" or "site"))
            return BadRequest();

        var actor = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var results = await CairnSearch.SearchAsync(db, actor, q, tag, type, cancellationToken);
        AuditRequestData.RecordResultCount(HttpContext, results.TotalReturned);
        return Ok(results);
    }
}
