using System.Security.Claims;
using Cairn.Server.Audit;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Cairn.Server.Indexing;

[ApiController, Authorize, Route("v1/search")]
public sealed class SearchController(UnifiedSearchService search) : ControllerBase
{
    [HttpGet]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> Search(
        [FromQuery] string? q,
        [FromQuery] string? type,
        [FromQuery] string? tag,
        [FromQuery] string? cursor,
        [FromQuery] int? limit,
        [FromQuery] bool includeSnippets = true,
        [FromQuery] Guid? workspaceId = null,
        CancellationToken cancellationToken = default)
    {
        q = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        tag = string.IsNullOrWhiteSpace(tag) ? null : tag.Trim();
        var normalizedType = UnifiedSearchService.NormalizeTypeFilter(type);

        if ((q is null && tag is null)
            || q?.Length > UnifiedSearchService.MaxQueryLength
            || tag?.Length > UnifiedSearchService.MaxTagLength
            || !UnifiedSearchService.IsValidTypeFilter(normalizedType)
            || workspaceId == Guid.Empty)
            return BadRequest();

        var effectiveLimit = limit ?? UnifiedSearchService.DefaultLimit;
        if (effectiveLimit is < 1 or > UnifiedSearchService.MaxLimit)
            return BadRequest();

        if (!string.IsNullOrWhiteSpace(cursor) && !UnifiedSearchService.TryDecodeCursor(cursor, out _))
            return BadRequest(new { error = "invalid_cursor" });

        var actor = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var result = await search.SearchAsync(new UnifiedSearchRequest(
            ActorUserId: actor,
            Query: q,
            Tag: tag,
            Type: normalizedType,
            Cursor: cursor,
            Limit: effectiveLimit,
            IncludeSnippets: includeSnippets,
            WorkspaceId: workspaceId), cancellationToken);

        AuditRequestData.RecordResultCount(HttpContext, result.TotalReturned);
        return Ok(result.ToPayload());
    }
}
