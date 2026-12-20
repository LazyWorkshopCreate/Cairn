using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Cairn.Server.Audit;
using Cairn.Server.Data;
using Cairn.Server.Identity;
using Cairn.Server.Indexing;
using Cairn.Server.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Files;

public sealed record IssueHtmlPreviewTicketRequest(
    Guid? RevisionId = null,
    string? BridgeNonce = null,
    string? Theme = "light");

[ApiController]
[Authorize]
[Route("v1/workspaces/{workspaceId:guid}/files/nodes/{nodeId:guid}")]
public sealed partial class HtmlPreviewController(
    CairnDbContext db,
    WorkspaceAccessService access,
    FileTreeService tree,
    HtmlPreviewPolicyEvaluator evaluator,
    ViewerHostPolicy viewerHost,
    TimeProvider clock) : ControllerBase
{
    private Guid CurrentUserId => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    [HttpGet("html-preview-meta")]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> GetMeta(
        Guid workspaceId,
        Guid nodeId,
        [FromQuery] Guid? revision = null,
        [FromQuery] Guid? revisionId = null,
        CancellationToken cancellationToken = default)
    {
        var (_, role) = await access.ResolveAsync(workspaceId, CurrentUserId, cancellationToken);
        if (role < WorkspaceRole.ReadOnly) return NotFound();

        var node = await ResolveHtmlNodeAsync(workspaceId, nodeId, cancellationToken);
        if (node is null) return NotFound();
        if (node.Kind != FileNodeKind.Html)
            return UnprocessableEntity(new { error = "invalid_document_format" });

        var requestedRevision = revision ?? revisionId;
        var evaluation = await evaluator.EvaluateAsync(workspaceId, node, requestedRevision, cancellationToken);
        if (evaluation is null) return NotFound();


        Response.Headers.CacheControl = "no-store";
        Response.Headers.XContentTypeOptions = "nosniff";
        return Ok(new
        {
            workspaceId = evaluation.WorkspaceId,
            nodeId = evaluation.NodeId,
            revisionId = evaluation.RevisionId,
            isRestricted = evaluation.IsRestricted,
            scanState = evaluation.ScanState,
            securityRiskLevel = evaluation.SecurityRiskLevel,
            securityCategories = evaluation.SecurityCategories,
            securityFindings = evaluation.SecurityFindings,
            hasRelativeAssets = evaluation.HasRelativeAssets,
            resolvedAssetCount = evaluation.ResolvedAssetCount,
            unresolvedAssetCount = evaluation.UnresolvedAssetCount,
            recommendedChannel = evaluation.RecommendedChannel,
            viewerAvailable = evaluation.ViewerAvailable,
            fallbackReason = evaluation.FallbackReason
        });
    }

    [HttpPost("html-preview-tickets")]
    [BrowserAntiforgery]
    [RequestSizeLimit(4096)]

    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> IssueTicket(
        Guid workspaceId,
        Guid nodeId,
        [FromBody] IssueHtmlPreviewTicketRequest? body = null,
        CancellationToken cancellationToken = default)
    {
        var theme = string.IsNullOrWhiteSpace(body?.Theme) ? "light" : body!.Theme!.Trim();
        if (theme is not ("light" or "dark"))
            return BadRequest(new { error = "invalid_theme" });

        var nonce = string.IsNullOrWhiteSpace(body?.BridgeNonce)
            ? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))
            : body!.BridgeNonce!.Trim();
        if (!BridgeNonceRegex().IsMatch(nonce))
            return BadRequest(new { error = "invalid_bridge_nonce" });

        var (_, role) = await access.ResolveAsync(workspaceId, CurrentUserId, cancellationToken);
        if (role < WorkspaceRole.ReadOnly) return NotFound();

        var user = await db.Owners.AsNoTracking()
            .SingleOrDefaultAsync(u => u.Id == CurrentUserId, cancellationToken);
        if (user is null)
            return Unauthorized();

        var node = await ResolveHtmlNodeAsync(workspaceId, nodeId, cancellationToken);
        if (node is null) return NotFound();
        if (node.Kind != FileNodeKind.Html)
            return UnprocessableEntity(new { error = "invalid_document_format" });

        var evaluation = await evaluator.EvaluateAsync(workspaceId, node, body?.RevisionId, cancellationToken);
        if (evaluation is null) return NotFound();


        if (evaluation.SecurityRiskLevel == ContentSecurityScanner.RiskHigh
            || evaluation.ScanState != "complete"
            || evaluation.RawHtml is null
            || evaluation.FallbackReason is "file_too_large" or "asset_limit_exceeded" or "external_resources")
        {
            return Conflict(new
            {
                error = "html_preview_blocked",
                reason = evaluation.FallbackReason ?? "scan_pending"
            });
        }

        if (viewerHost.Origin is not { } origin)
        {
            return Conflict(new
            {
                error = "viewer_origin_unconfigured",
                reason = "viewer_origin_unconfigured"
            });
        }

        AuditRequestData.RecordResource(HttpContext, "document", node.Id, workspaceId);

        var rawTicket = ViewerHtmlPreviewController.GenerateOpaqueToken();
        var now = clock.GetUtcNow();
        var expiresAt = now.AddSeconds(60);

        db.HtmlPreviewTickets.Add(new HtmlPreviewTicket
        {
            Id = Guid.NewGuid(),
            TokenHash = ViewerHtmlPreviewController.HashToken(origin + "\n" + rawTicket),
            WorkspaceId = workspaceId,
            FileNodeId = node.Id,
            RevisionId = evaluation.RevisionId,
            UserId = user.Id,
            AuthVersion = user.AuthVersion,
            BridgeNonce = nonce,
            Theme = theme,
            CreatedAt = now,
            ExpiresAt = expiresAt
        });
        await db.SaveChangesAsync(cancellationToken);

        Response.Headers.CacheControl = "no-store";
        Response.Headers.XContentTypeOptions = "nosniff";
        return Ok(new
        {
            ticket = rawTicket,
            viewerOrigin = origin,
            viewerEntryUrl = $"{origin}/v1/viewer/html-preview/{rawTicket}",
            expiresAt,
            revisionId = evaluation.RevisionId,
            bridgeNonce = nonce
        });
    }

    private async Task<FileNode?> ResolveHtmlNodeAsync(
        Guid workspaceId,
        Guid nodeId,
        CancellationToken cancellationToken)
    {
        var node = await db.FileNodes.AsNoTracking().SingleOrDefaultAsync(
            item => item.Id == nodeId && item.WorkspaceId == workspaceId && item.DeletedAt == null && item.ParentId != null,
            cancellationToken);
        if (node is null || node.CurrentRevisionId is null) return null;
        if (!await tree.IsActiveNodeAsync(workspaceId, node.Id, cancellationToken)) return null;
        return node;
    }

    [GeneratedRegex("^[0-9a-fA-F]{16,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex BridgeNonceRegex();
}
