using System.Security.Cryptography;
using System.Text;
using Cairn.Server.Audit;
using Cairn.Server.Data;
using Cairn.Server.Indexing;
using Cairn.Server.Workspaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Files;

[ApiController, Cairn.Server.Hosting.PublicSurface]

public sealed class ViewerHtmlPreviewController(
    CairnDbContext db,
    WorkspaceAccessService access,
    FileTreeService tree,
    HtmlPreviewPolicyEvaluator evaluator,
    ViewerHostPolicy viewerHost,
    TimeProvider clock) : ControllerBase
{
    internal static string HashToken(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    internal static string GenerateOpaqueToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    [HttpGet("/v1/viewer/html-preview/{ticket}"), Cairn.Server.Hosting.RequiresWriteLease]

    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> DeliverHtml(
        string ticket,
        CancellationToken cancellationToken = default)
    {
        if (viewerHost.Origin is not { } viewerOrigin || !IsValidTicketFormat(ticket))
            return NotFound();

        var tokenHash = HashToken(viewerOrigin + "\n" + ticket);
        var now = clock.GetUtcNow();

        var consumed = await db.HtmlPreviewTickets
            .Where(item => item.TokenHash == tokenHash && item.ConsumedAt == null && item.ExpiresAt > now)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.ConsumedAt, now), cancellationToken);
        if (consumed != 1)
            return NotFound();

        var record = await db.HtmlPreviewTickets.AsNoTracking()
            .SingleOrDefaultAsync(item => item.TokenHash == tokenHash, cancellationToken);
        if (record is null)
            return NotFound();

        var user = await db.Owners.AsNoTracking()
            .SingleOrDefaultAsync(u => u.Id == record.UserId, cancellationToken);
        if (user is null || user.AuthVersion != record.AuthVersion)
            return NotFound();

        var (_, role) = await access.ResolveAsync(record.WorkspaceId, record.UserId, cancellationToken);
        if (role < WorkspaceRole.ReadOnly)
            return NotFound();

        AuditRequestData.RecordActor(HttpContext, record.UserId, "viewer_ticket");
        AuditRequestData.RecordResource(HttpContext, "document", record.FileNodeId, record.WorkspaceId);

        var node = await db.FileNodes.AsNoTracking().SingleOrDefaultAsync(
            item => item.Id == record.FileNodeId
                && item.WorkspaceId == record.WorkspaceId
                && item.DeletedAt == null
                && item.ParentId != null,
            cancellationToken);
        if (node is null || node.Kind != FileNodeKind.Html || node.CurrentRevisionId is null
            || !await tree.IsActiveNodeAsync(record.WorkspaceId, node.Id, cancellationToken))
        {
            return NotFound();
        }

        var evaluation = await evaluator.EvaluateAsync(
            record.WorkspaceId, node, record.RevisionId, cancellationToken);
        if (evaluation is null)
            return NotFound();

        if (evaluation.IsRestricted
            || evaluation.SecurityRiskLevel != ContentSecurityScanner.RiskNone
            || evaluation.ScanState != "complete"
            || evaluation.RawHtml is null
            || evaluation.DocumentPath is null
            || evaluation.FallbackReason is "file_too_large" or "asset_limit_exceeded" or "external_resources")
        {
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = "html_preview_blocked",
                reason = evaluation.FallbackReason ?? "blocked"
            });
        }

        var html = await HtmlInteractivePreviewAnalyzer.PrepareResponseHtmlAsync(
            evaluation.RawHtml, record.BridgeNonce, record.Theme, cancellationToken);
        Response.Headers.ContentSecurityPolicy =
            ViewerHostPolicy.InteractivePreviewCsp(viewerOrigin);
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers.CacheControl = "no-store";
        Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
        return Content(html, "text/html; charset=utf-8");
    }

    private static bool IsValidTicketFormat(string? ticket)
    {
        if (string.IsNullOrWhiteSpace(ticket) || ticket.Length is < 32 or > 128)
            return false;
        foreach (var ch in ticket)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_'))
                return false;
        }
        return true;
    }

}
