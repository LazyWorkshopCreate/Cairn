using System.Security.Claims;
using Cairn.Server.Audit;
using Cairn.Server.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Cairn.Server.Files;

[ApiController]
[Authorize]
[EnableRateLimiting("compare")]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
[Route("v1/workspaces/{workspaceId:guid}/files/link-audit")]
public sealed class FileLinkAuditController(
    WorkspaceAccessService access,
    FileLinkAuditService audit) : ControllerBase
{
    private Guid? CurrentUserId => Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    [HttpGet]
    public async Task<IActionResult> Get(
        Guid workspaceId,
        [FromQuery] string? rootNodeId = null,
        [FromQuery] string? nodeId = null,
        [FromQuery] bool includeValid = false,
        [FromQuery] string? limit = null,
        CancellationToken cancellationToken = default)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers.XContentTypeOptions = "nosniff";

        var userId = CurrentUserId;
        if (userId is null) return Unauthorized();
        var (_, role) = await access.ResolveAsync(workspaceId, userId, cancellationToken);
        if (role < WorkspaceRole.ReadOnly) return NotFound();

        if (!TryParseOptionalGuid(rootNodeId, out var parsedRootId)
            || !TryParseOptionalGuid(nodeId, out var parsedNodeId)
            || (parsedRootId is not null && parsedNodeId is not null)
            || parsedRootId == Guid.Empty
            || parsedNodeId == Guid.Empty)
            return BadRequest(new { error = "invalid_scope" });

        var parsedLimit = FileLinkAuditService.DefaultLimit;
        if (!string.IsNullOrWhiteSpace(limit)
            && (!int.TryParse(limit, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out parsedLimit)
                || parsedLimit is < 1 or > FileLinkAuditService.MaxLimit))
            return BadRequest(new { error = "invalid_limit" });

        var outcome = await audit.AuditAsync(workspaceId, userId.Value,
            parsedRootId, parsedNodeId, includeValid, parsedLimit, cancellationToken);
        switch (outcome.Error)
        {
            case FileLinkAuditError.InvalidScope:
                return BadRequest(new { error = "invalid_scope" });
            case FileLinkAuditError.InvalidLimit:
                return BadRequest(new { error = "invalid_limit" });
            case FileLinkAuditError.ScopeNotFound:
                return NotFound();
            case FileLinkAuditError.UnsupportedNodeKind:
                return UnprocessableEntity(new { error = "unsupported_node_kind" });
        }

        var result = outcome.Response!;
        AuditRequestData.RecordResource(HttpContext, "workspace", workspaceId, workspaceId);
        AuditRequestData.RecordResultCount(HttpContext, result.TotalLinksChecked);
        return Ok(result);
    }

    private static bool TryParseOptionalGuid(string? raw, out Guid? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        if (!Guid.TryParse(raw.Trim(), out var parsed)) return false;
        value = parsed;
        return true;
    }
}
