using System.Security.Claims;
using Cairn.Server.Data;
using Cairn.Server.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Sites;

[ApiController]
[Authorize]
[Route("v1/sites/{siteId:guid}")]
public sealed class SitePublicLinksController(CairnDbContext db, SiteAccessService access, SiteHostPolicy hostPolicy,
    TimeProvider clock) : ControllerBase
{
    private Guid UserId => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    [HttpGet("public-links")]
    public async Task<IActionResult> List(Guid siteId, CancellationToken cancellationToken)
    {
        if (!await IsManager(siteId, cancellationToken)) return NotFound();
        var links = await db.SitePublicLinks.AsNoTracking().Where(link => link.SiteId == siteId)
            .OrderByDescending(link => link.CreatedAt).ToListAsync(cancellationToken);
        return Ok(links.Select(View));
    }

    [HttpPut("sharing")]
    [Cairn.Server.Identity.BrowserAntiforgery]
    public async Task<IActionResult> SetSharing(Guid siteId, [FromBody] SharingRequest request,
        CancellationToken cancellationToken)
    {
        var allowDirectPublicOverride = await access.IsOwnerAsync(siteId, UserId, cancellationToken);
        if (!request.Enabled)
        {
            var outcome = await SitePublicLinkAccess.TransitionSharingAsync(
                db, clock, siteId, UserId, allowDirectPublicOverride,
                enabled: false, newLink: null, cancellationToken);
            return outcome switch
            {
                SitePublicLinkAccess.SharingTransitionOutcome.Updated => NoContent(),
                SitePublicLinkAccess.SharingTransitionOutcome.OwnerOnly => StatusCode(403, new
                {
                    error = "owner_only",
                    message = "当前站点已设为直接公开，仅所有者可切换或关闭公开访问。"
                }),
                _ => NotFound()
            };
        }
        if (!Valid(request.AccessCode, request.DurationHours)) return BadRequest();
        var link = NewLink(siteId, request.AccessCode, request.DurationHours);
        var enableOutcome = await SitePublicLinkAccess.TransitionSharingAsync(
            db, clock, siteId, UserId, allowDirectPublicOverride,
            enabled: true, newLink: link, cancellationToken);
        return enableOutcome switch
        {
            SitePublicLinkAccess.SharingTransitionOutcome.Updated => Ok(View(link)),
            SitePublicLinkAccess.SharingTransitionOutcome.OwnerOnly => StatusCode(403, new
            {
                error = "owner_only",
                message = "当前站点已设为直接公开，仅所有者可切换或关闭公开访问。"
            }),
            _ => NotFound()
        };
    }

    [HttpPost("public-links")]
    [Cairn.Server.Identity.BrowserAntiforgery]
    public async Task<IActionResult> Create(Guid siteId, [FromBody] LinkRequest request,
        CancellationToken cancellationToken)
    {
        if (!Valid(request.AccessCode, request.DurationHours)) return BadRequest();
        // Record the sharing epoch observed before the lock. If a disable/re-enable cycle commits
        // between this pre-check and the site row lock, issuing a link in the old epoch would revive
        // access that an administrator already turned off once.
        var (initial, initialRole) = await access.ResolveAsync(siteId, UserId, cancellationToken, includePublic: false);
        if (initial is null || initialRole < WorkspaceRole.Admin
            || !initial.IsPublic || !initial.PublicLinksOnly)
            return NotFound();
        var expectedGeneration = initial.SharingGeneration;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var site = await SitePublicLinkAccess.LockSiteAsync(db, siteId, cancellationToken);
        if (site is null) return NotFound();
        var liveRole = await access.RecheckWriteRoleAsync(site, UserId, cancellationToken);
        if (liveRole < WorkspaceRole.Admin) return NotFound();
        if (!site.IsPublic || !site.PublicLinksOnly) return NotFound();
        if (site.SharingGeneration != expectedGeneration)
            return Conflict(new
            {
                error = "sharing_changed",
                message = "分享状态在签发期间发生了变化，请重试。"
            });
        var link = NewLink(siteId, request.AccessCode, request.DurationHours);
        db.SitePublicLinks.Add(link);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return StatusCode(StatusCodes.Status201Created, View(link));
    }

    [HttpDelete("public-links/{linkId:guid}")]
    [Cairn.Server.Identity.BrowserAntiforgery]
    public async Task<IActionResult> Revoke(Guid siteId, Guid linkId, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var site = await SitePublicLinkAccess.LockSiteAsync(db, siteId, cancellationToken);
        if (site is null) return NotFound();
        // SOL-R1-26: a non-browser (device/API) channel must not learn about or mutate links on a
        // restricted site through the browser session flow. Match the list/create channel rule.
        var liveRole = await access.RecheckWriteRoleAsync(site, UserId, cancellationToken);
        if (liveRole < WorkspaceRole.Admin) return NotFound();
        var changed = await db.SitePublicLinks.Where(link => link.Id == linkId && link.SiteId == siteId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(link => link.RevokedAt, clock.GetUtcNow()),
                cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return changed == 1 ? NoContent() : NotFound();
    }

    [HttpPut("public-links/{linkId:guid}/state")]
    public async Task<IActionResult> SetState(Guid siteId, Guid linkId, StateRequest request, CancellationToken ct)
    {
        if (request.State is not ("active" or "paused")) return BadRequest();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var site = await SitePublicLinkAccess.LockSiteAsync(db, siteId, ct);
        if (site is null || !site.IsPublic || !site.PublicLinksOnly
            || await access.RecheckWriteRoleAsync(site, UserId, ct) < WorkspaceRole.Admin) return NotFound();
        var now = clock.GetUtcNow();
        var links = db.SitePublicLinks.Where(link => link.Id == linkId && link.SiteId == siteId
            && link.RevokedAt == null && (link.ExpiresAt == null || link.ExpiresAt > now));
        var changed = request.State == "paused"
            ? await links.ExecuteUpdateAsync(set => set.SetProperty(link => link.PausedAt, link => link.PausedAt ?? now), ct)
            : await links.ExecuteUpdateAsync(set => set.SetProperty(link => link.PausedAt, (DateTimeOffset?)null), ct);
        await transaction.CommitAsync(ct);
        return changed == 1 ? NoContent() : NotFound();
    }

    private bool Valid(string? code, int? durationHours) =>
        (code is null || code.Length is >= 6 and <= 64)
        && (durationHours is null || durationHours is >= 1 and <= 720);

    private SitePublicLink NewLink(Guid siteId, string? code, int? durationHours) => new()
    {
        SiteId = siteId, Slug = SitePublicLinkAccess.NewSlug(),
        CodeHash = SitePublicLinkAccess.HashCode(code), CreatedAt = clock.GetUtcNow(),
        ExpiresAt = durationHours is { } hours ? clock.GetUtcNow().AddHours(hours) : null
    };

    private object View(SitePublicLink link) => new
    {
        link.Id, link.CreatedAt, link.ExpiresAt, link.PausedAt, link.RevokedAt,
        requiresCode = link.CodeHash is not null,
        url = hostPolicy.BaseUrl is null ? $"/p/{link.Slug}" : new Uri(hostPolicy.BaseUrl, $"p/{link.Slug}").AbsoluteUri
    };

    private Task<bool> IsManager(Guid siteId, CancellationToken cancellationToken) =>
        access.IsOwnerAsync(siteId, UserId, cancellationToken);

    public sealed record SharingRequest(bool Enabled, string? AccessCode, int? DurationHours);
    public sealed record LinkRequest(string? AccessCode, int? DurationHours);
    public sealed record StateRequest(string State);
}
