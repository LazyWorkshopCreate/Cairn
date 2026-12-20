using System.Security.Cryptography;
using System.Text.Json;
using Cairn.Server.Data;
using Cairn.Server.Files;
using Cairn.Server.Hosting;
using Cairn.Server.Identity;
using Cairn.Server.Indexing;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Tasks;

[ApiController]
public sealed class TaskAttachmentInteractivePreviewController(
    TaskAttachmentService attachments, CairnDbContext db, ViewerHostPolicy viewer,
    IDataProtectionProvider protection) : ControllerBase
{
    private sealed record PreviewGrant(Guid ProjectId, Guid AttachmentId, Guid OwnerId, long AuthVersion,
        string Origin, string BridgeNonce);

    private readonly ITimeLimitedDataProtector tickets = protection.CreateProtector("Cairn.TaskAttachmentPreview.v1")
        .ToTimeLimitedDataProtector();

    [HttpPost("v1/projects/{projectId:guid}/tasks/attachments/{attachmentId:guid}/preview-ticket"), BrowserAntiforgery]
    [EnableRateLimiting("task-write")]
    public async Task<IActionResult> Issue(Guid projectId, Guid attachmentId, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (viewer.Origin is not { } origin) return Ok(new { fallbackReason = "viewer_origin_unconfigured" });
        var actor = RequestSourceAttribution.FromPrincipal(User);
        var (source, fallbackReason) = await ReadEligibleHtml(projectId, attachmentId, actor.ActorId, ct);
        if (source is null) return Ok(new { fallbackReason });
        var version = await db.Owners.Where(owner => owner.Id == actor.ActorId).Select(owner => owner.AuthVersion).SingleAsync(ct);
        var bridgeNonce = Guid.NewGuid().ToString("N");
        var grant = new PreviewGrant(projectId, attachmentId, actor.ActorId, version, origin, bridgeNonce);
        var ticket = tickets.Protect(JsonSerializer.Serialize(grant), TimeSpan.FromMinutes(1));
        return Ok(new { url = $"/v1/viewer/html-preview/attachment/{ticket}", bridgeNonce });
    }

    [HttpGet("v1/viewer/html-preview/attachment/{ticket}"), PublicSurface, EnableRateLimiting("task-read")]
    public async Task<IActionResult> Deliver(string ticket, CancellationToken ct)
    {
        if (ticket.Length > 1024 || viewer.Origin is not { } origin) return NotFound();
        PreviewGrant? grant;
        try { grant = JsonSerializer.Deserialize<PreviewGrant>(tickets.Unprotect(ticket)); }
        catch (Exception error) when (error is CryptographicException or FormatException or JsonException)
        { return NotFound(); }

        if (grant is null || grant.Origin != origin || !await db.Owners.AnyAsync(
                owner => owner.Id == grant.OwnerId && owner.AuthVersion == grant.AuthVersion, ct))
            return NotFound();

        var (source, _) = await ReadEligibleHtml(grant.ProjectId, grant.AttachmentId, grant.OwnerId, ct);
        if (source is null) return StatusCode(StatusCodes.Status403Forbidden);

        Response.Headers.CacheControl = "no-store";
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers.ContentSecurityPolicy = ViewerHostPolicy.InteractivePreviewCsp(origin);
        var html = await HtmlInteractivePreviewAnalyzer.PrepareResponseHtmlAsync(
            source, grant.BridgeNonce, cancellationToken: ct);
        return Content(html, "text/html; charset=utf-8");
    }

    private async Task<(string? Source, string? FallbackReason)> ReadEligibleHtml(
        Guid projectId, Guid attachmentId, Guid ownerId, CancellationToken ct)
    {
        var metadata = await attachments.ReadAsync(projectId, attachmentId, ownerId, ct);
        if (metadata.PreviewKind != "html_sandbox" ||
            !Path.GetExtension(metadata.FileName).Equals(".html", StringComparison.OrdinalIgnoreCase))
            return (null, "unsupported_attachment");
        if (metadata.SizeBytes > HtmlInteractivePreviewAnalyzer.MaxHtmlBytes)
            return (null, "file_too_large");

        var content = await attachments.OpenContentAsync(projectId, attachmentId, ownerId, download: true, ct);
        await using var stream = content.Stream;
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, ct);
        var source = System.Text.Encoding.UTF8.GetString(buffer.ToArray());
        if (ContentSecurityScanner.ScanRaw(source, FileNodeKind.Html, isSite: false).ToDeterministicAssessment().IsHighRisk)
            return (null, "high_risk_content");
        var analysis = await HtmlInteractivePreviewAnalyzer.AnalyzeRelativeAssetsAsync(
            source, [metadata.FileName], _ => Task.FromResult(new HtmlAssetResolution(null, false)), ct,
            requireSelfContained: true);
        if (analysis.ParseExceededLimit || analysis.AssetLimitExceeded)
            return (null, "asset_limit_exceeded");
        return analysis.RequiresExternalResources ? (null, "external_resources") : (source, null);
    }
}
