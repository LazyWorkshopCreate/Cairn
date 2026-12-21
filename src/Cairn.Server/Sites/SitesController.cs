using System.ComponentModel.DataAnnotations;
using System.Data;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Cairn.Server.AgentInstructions;
using Cairn.Server.Audit;
using Cairn.Server.Data;
using Cairn.Server.Files;
using Cairn.Server.Identity;
using Cairn.Server.Indexing;
using Cairn.Server.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Sites;

[ApiController]
[Authorize]
[Route("v1/sites")]

public sealed class SitesController(CairnDbContext db, SiteAccessService access, TimeProvider clock,
    ILogger<SitesController> logger, ResourceAgentInstructionService instructions,
    SiteHostPolicy hostPolicy, IConfiguration configuration,
    SearchDocumentWriter? searchDocs = null) : ControllerBase
{
    private SearchDocumentWriter SearchDocs => searchDocs ?? new SearchDocumentWriter(db, CjkBigramSearchTokenizer.Default);
    private Guid? UserId => Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        var userId = UserId!.Value;
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var ids = await SiteAccessService.ReadableBy(db, userId)
            .OrderBy(site => site.Title).Select(site => site.Id).ToListAsync(cancellationToken);
        var browser = !McpAuthConstants.HasDeviceAuthMethod(User);
        var summaries = await instructions.SummariesAsync(AgentResourceKind.Site, [.. ids], userId, browser, cancellationToken);
        var sites = new List<(Site Site, WorkspaceRole Role)>();
        foreach (var id in ids)
        {
            var (site, role) = await access.ResolveAsync(id, userId, cancellationToken);
            if (site is not null && role >= WorkspaceRole.ReadOnly)
            {
                sites.Add((site, role));
            }
        }
        var ownerIds = sites.Select(item => item.Site.OwnerUserId).Distinct().ToArray();
        var ownerNames = ownerIds.Length == 0
            ? new Dictionary<Guid, string>()
            : await db.Owners.WithDisplayNames().Where(user => ownerIds.Contains(user.Id))
                .ToDictionaryAsync(user => user.Id, _ => LocalOwner.Name, cancellationToken);
        var result = new List<SiteView>(sites.Count);
        foreach (var (site, role) in sites)
        {
            var rule = summaries.GetValueOrDefault(site.Id);
            result.Add(View(site, role, ownerNames.GetValueOrDefault(site.OwnerUserId, UserDisplayNames.Unknown)) with
            {
                HasAgentInstructions = rule?.HasContent == true,
                AgentInstructionsUpdatedAt = rule?.UpdatedAt,
                CanEditAgentInstructions = rule is not null && role >= WorkspaceRole.Admin
            });
        }
        await transaction.CommitAsync(cancellationToken);
        AuditRequestData.RecordResultCount(HttpContext, result.Count);
        return Ok(result);
    }

    [HttpGet("{siteId:guid}")]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> Get(Guid siteId, CancellationToken cancellationToken)
    {
        var (site, role) = await access.ResolveAsync(siteId, UserId, cancellationToken);
        if (site is null || role < WorkspaceRole.ReadOnly)
            return NotFound();
        Response.Headers.ETag = Tag(site.MetadataVersion);
        var ownerDisplayName = await OwnerNameAsync(site.OwnerUserId, cancellationToken);
        var rule = await instructions.GetVisibleAsync(AgentResourceKind.Site, siteId, UserId,
            !McpAuthConstants.HasDeviceAuthMethod(User), cancellationToken);
        return Ok(View(site, role, ownerDisplayName) with
        {
            HasAgentInstructions = rule?.HasContent == true,
            AgentInstructionsUpdatedAt = rule?.UpdatedAt,
            CanEditAgentInstructions = rule?.CanEdit == true,
            AgentInstructions = rule
        });
    }

    [HttpPost]
    [Cairn.Server.Identity.BrowserAntiforgery]
    public async Task<IActionResult> Create([FromBody] CreateSite request, CancellationToken cancellationToken)
    {
        var title = request.Title?.Trim();
        if (string.IsNullOrWhiteSpace(title) || title.Length > 200) return UnprocessableEntity();
        var site = new Site { OwnerUserId = UserId!.Value, Title = title, CreatedAt = clock.GetUtcNow() };
        await SearchDocumentWriter.ExecuteAtomicAsync(db, async ct =>
        {
            await SiteLexicalIndexWorker.LockSiteAsync(db, site.Id, ct);
            db.Sites.Add(site);
            await db.SaveChangesAsync(ct);
            await SearchDocs.UpsertSiteAsync(site.Id, ct);
        }, cancellationToken);
        var ownerDisplayName = await OwnerNameAsync(site.OwnerUserId, cancellationToken);
        return CreatedAtAction(nameof(Get), new { siteId = site.Id }, View(site, WorkspaceRole.Owner, ownerDisplayName));
    }

    [HttpPut("{siteId:guid}/metadata")]
    [Cairn.Server.Identity.BrowserAntiforgery]
    public async Task<IActionResult> SetMetadata(Guid siteId, [FromBody] SiteMetadataRequest request,
        CancellationToken cancellationToken)
    {
        var (site, role) = await access.ResolveAsync(siteId, UserId, cancellationToken);
        if (site is null || role < WorkspaceRole.ReadOnly)
            return NotFound();
        if (role < WorkspaceRole.Admin) return Forbid();
        var title = request.Title?.Trim();
        var metadata = HumanMetadata.Validate(request.Description, request.Tags);
        if (string.IsNullOrWhiteSpace(title) || title.Length > 200)
            return UnprocessableEntity(new { field = "title", message = "站点标题须为 1–200 个字符。" });
        if (metadata is null)
            return (request.Description?.Trim().Length ?? 0) > 1000
                ? UnprocessableEntity(new { field = "description", message = "人工简介不能超过 1000 个字符。" })
                : UnprocessableEntity(new { field = "tags", message = "最多可填写 20 个标签，每个标签须为 1–40 个字符。" });
        if (string.IsNullOrEmpty(Request.Headers.IfMatch)) return StatusCode(428);
        if (Request.Headers.IfMatch.ToString() != Tag(site.MetadataVersion))
        {
            Response.Headers.ETag = Tag(site.MetadataVersion);
            return StatusCode(412, new
            {
                error = "revision_conflict",
                message = "站点信息已被其他操作更新，请刷新最新版本后重试。",
                currentVersion = site.MetadataVersion
            });
        }
        var changed = await SearchDocumentWriter.ExecuteAtomicAsync(db, async ct =>
        {
            await SiteLexicalIndexWorker.LockSiteAsync(db, siteId, ct);
            var updated = await SitesManagedByActor().Where(item => item.Id == siteId && item.MetadataVersion == site.MetadataVersion)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Title, title)
                    .SetProperty(item => item.Description, metadata.Value.Description)
                    .SetProperty(item => item.Tags, metadata.Value.Tags)
                    .SetProperty(item => item.MetadataVersion, item => item.MetadataVersion + 1), ct);
            if (updated == 1)
                await SearchDocs.UpsertSiteAsync(siteId, ct);
            return updated;
        }, cancellationToken);
        if (changed != 1)
            return StatusCode(412, new { error = "revision_conflict", message = "站点信息已被其他操作更新，请刷新最新版本后重试。" });
        Response.Headers.ETag = Tag(site.MetadataVersion + 1);
        return Ok(new { site.Id, title, metadata.Value.Description, metadata.Value.Tags,
            metadataVersion = site.MetadataVersion + 1 });
    }

    [HttpPut("{siteId:guid}/visibility")]
    [Cairn.Server.Identity.BrowserAntiforgery]
    public async Task<IActionResult> SetVisibility(Guid siteId, [FromBody] VisibilityRequest request,
        CancellationToken cancellationToken)
    {
        var site = await SitesOwnedByActor().SingleOrDefaultAsync(item => item.Id == siteId,
            cancellationToken);
        if (site is null) return await OwnerForbiddenOrNotFoundAsync(siteId, cancellationToken);
        if (!string.IsNullOrEmpty(Request.Headers.IfMatch)
            && Request.Headers.IfMatch.ToString() != Tag(site.MetadataVersion))
            return StatusCode(412, new { error = "revision_conflict", message = "站点信息已被其他操作更新，请刷新最新版本后重试。", currentVersion = site.MetadataVersion });
        if (request.IsPublic && site.PublicLinksOnly && !request.RevokePublicLinks)
            return Conflict(new { error = "use_public_links", message = "当前站点已启用链接分享模式，请确认撤销已有分享链接后再直接公开。" });

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var expectedVersion = site.MetadataVersion;
        var changed = await SitesOwnedByActor()
            .Where(item => item.Id == siteId && item.MetadataVersion == expectedVersion)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.IsPublic, request.IsPublic)
                .SetProperty(item => item.PublicLinksOnly, false)
                .SetProperty(item => item.SharingGeneration, item => item.SharingGeneration + 1)
                .SetProperty(item => item.MetadataVersion, item => item.MetadataVersion + 1),
                cancellationToken);
        if (changed != 1) return StatusCode(412, new { error = "revision_conflict", message = "站点信息已被其他操作更新，请刷新最新版本后重试。" });

        if (!request.IsPublic || (request.IsPublic && site.PublicLinksOnly && request.RevokePublicLinks))
        {
            await db.SitePublicLinks.Where(link => link.SiteId == siteId && link.RevokedAt == null)
                .ExecuteUpdateAsync(setters => setters.SetProperty(link => link.RevokedAt, clock.GetUtcNow()),
                    cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        Response.Headers.ETag = Tag(expectedVersion + 1);
        return NoContent();
    }

    [HttpPut("{siteId:guid}/custom-subdomain")]
    [Cairn.Server.Identity.BrowserAntiforgery]
    public async Task<IActionResult> SetCustomSubdomain(Guid siteId, [FromBody] CustomSubdomainRequest request,
        CancellationToken cancellationToken)
    {
        var site = await SitesOwnedByActor().AsNoTracking().SingleOrDefaultAsync(item => item.Id == siteId,
            cancellationToken);
        if (site is null) return await OwnerForbiddenOrNotFoundAsync(siteId, cancellationToken);
        Response.Headers.ETag = Tag(site.MetadataVersion);
        if (string.IsNullOrEmpty(Request.Headers.IfMatch)) return StatusCode(428);
        if (Request.Headers.IfMatch.ToString() != Tag(site.MetadataVersion))
            return StatusCode(412, new { error = "revision_conflict", message = "站点信息已被其他操作更新，请刷新最新版本后重试。", currentVersion = site.MetadataVersion });

        var actorId = UserId!.Value;
        var (error, updatedSubdomain) = await SiteDomainGovernance.SetCustomSubdomainAsync(
            db, site, site.MetadataVersion, request.Subdomain, actorId, hostPolicy, clock.GetUtcNow(), cancellationToken);
        if (error is not null)
            return StatusCode(error.StatusCode, new { error = error.ErrorCode, message = error.Message });

        var updatedSite = new Site
        {
            Id = site.Id,
            IsPublic = site.IsPublic,
            PublicLinksOnly = site.PublicLinksOnly,
            CustomSubdomain = updatedSubdomain
        };
        var nextVersion = site.MetadataVersion + 1;
        Response.Headers.ETag = Tag(nextVersion);
        return Ok(new
        {
            site.Id,
            customSubdomain = updatedSubdomain,
            customSubdomainActive = IsCustomSubdomainActive(updatedSite),
            siteUrl = hostPolicy.BaseUrl is null ? null : hostPolicy.BuildCanonicalSiteUri(updatedSite).AbsoluteUri,
            metadataVersion = nextVersion
        });
    }

    [HttpPut("{siteId:guid}/csp-policy")]
    [Cairn.Server.Identity.BrowserAntiforgery]
    public async Task<IActionResult> SetCspPolicy(Guid siteId, [FromBody] SiteCspPolicyRequest request,
        CancellationToken cancellationToken)
    {
        var site = await SitesOwnedByActor().AsNoTracking().SingleOrDefaultAsync(item => item.Id == siteId,
            cancellationToken);
        if (site is null) return await OwnerForbiddenOrNotFoundAsync(siteId, cancellationToken);
        Response.Headers.ETag = Tag(site.MetadataVersion);
        if (string.IsNullOrEmpty(Request.Headers.IfMatch)) return StatusCode(428);
        if (Request.Headers.IfMatch.ToString() != Tag(site.MetadataVersion))
            return StatusCode(412, new { error = "revision_conflict", message = "站点信息已被其他操作更新，请刷新最新版本后重试。", currentVersion = site.MetadataVersion });

        var input = new SiteCspPolicy(
            request.AllowWasm, request.AllowWorkers, request.AllowSelfFrames,
            request.ScriptOrigins, request.ConnectOrigins);
        var (error, policy) = await SiteDomainGovernance.SetCspPolicyAsync(
            db, site, site.MetadataVersion, input, configuration, cancellationToken);
        if (error is not null)
            return StatusCode(error.StatusCode, new { error = error.ErrorCode, message = error.Message, field = error.Field });

        var nextVersion = site.MetadataVersion + 1;
        Response.Headers.ETag = Tag(nextVersion);
        return Ok(new
        {
            site.Id,
            cspPolicy = policy,
            metadataVersion = nextVersion
        });
    }

    [HttpDelete("{siteId:guid}")]
    [Cairn.Server.Identity.BrowserAntiforgery]
    public async Task<IActionResult> Delete(Guid siteId, [FromServices] IImmutableBlobStore blobs,
        CancellationToken cancellationToken)
    {
        var site = await SitesOwnedByActor().AsNoTracking().SingleOrDefaultAsync(
            item => item.Id == siteId, cancellationToken);
        if (site is null) return await OwnerForbiddenOrNotFoundAsync(siteId, cancellationToken);
        if (string.IsNullOrEmpty(Request.Headers.IfMatch)) return StatusCode(428);
        if (Request.Headers.IfMatch.ToString() != Tag(site.MetadataVersion))
            return StatusCode(412, new { error = "revision_conflict", message = "站点信息已被其他操作更新，请刷新最新版本后重试。", currentVersion = site.MetadataVersion });

        var blobKeys = await (from asset in db.SiteAssets.AsNoTracking()
                              join release in db.SiteReleases.AsNoTracking() on asset.SiteReleaseId equals release.Id
                              where release.SiteId == siteId
                              select asset.BlobKey).ToListAsync(cancellationToken);

        await using var deleteTx = await db.Database.BeginTransactionAsync(cancellationToken);
        await SiteLexicalIndexWorker.LockSiteAsync(db, siteId, cancellationToken);
        var changed = await SitesOwnedByActor().Where(item => item.Id == siteId
                && item.MetadataVersion == site.MetadataVersion)
            .ExecuteDeleteAsync(cancellationToken);
        if (changed != 1) return StatusCode(412, new { error = "revision_conflict", message = "站点信息已被其他操作更新，请刷新最新版本后重试。" });
        await SiteDomainGovernance.UpsertReservationAsync(
            db, site.CustomSubdomain, siteId: null, UserId!.Value, clock.GetUtcNow(), cancellationToken);
        await SearchDocs.DeleteSiteAsync(siteId, cancellationToken);
        await deleteTx.CommitAsync(cancellationToken);

        foreach (var key in blobKeys)
        {
            try { await blobs.DeleteAsync(key, CancellationToken.None); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or InvalidOperationException)
            {
                logger.LogWarning(exception, "站点 {SiteId} 删除后未能清理静态文件 {BlobKey}。", siteId, key);
            }
        }
        return NoContent();
    }

    private async Task<IActionResult> OwnerForbiddenOrNotFoundAsync(Guid siteId, CancellationToken cancellationToken) =>
        await IsManager(siteId, cancellationToken)
            ? StatusCode(403, new { error = "owner_only", message = "仅站点所有者可执行此操作。" })
            : NotFound();

    private IQueryable<Site> SitesOwnedByActor() => SiteAccessService.OwnedBy(db, UserId);
    private IQueryable<Site> SitesManagedByActor() => SitesOwnedByActor();
    private Task<bool> IsOwner(Guid siteId, CancellationToken ct) => access.IsOwnerAsync(siteId, UserId, ct);
    private Task<bool> IsManager(Guid siteId, CancellationToken ct) => IsOwner(siteId, ct);

    private async Task<string> OwnerNameAsync(Guid ownerUserId, CancellationToken cancellationToken) =>
        await db.Owners.WithDisplayNames().Where(user => user.Id == ownerUserId)
            .Select(user => user.DisplayName).FirstOrDefaultAsync(cancellationToken) ?? UserDisplayNames.Unknown;

    private static string Tag(long version) => $"\"m{version}\"";
    private static bool IsCustomSubdomainActive(Site site) =>
        !string.IsNullOrWhiteSpace(site.CustomSubdomain)
        && site.IsPublic
        && !site.PublicLinksOnly;

    private SiteView View(Site site, WorkspaceRole role, string ownerDisplayName) =>
        new(site.Id, site.Title, site.Description, site.Tags, site.MetadataVersion,
            site.IsPublic, site.PublicLinksOnly, site.CurrentReleaseId, role,
            site.CustomSubdomain, IsCustomSubdomainActive(site),
            hostPolicy.SitePath(site),
            hostPolicy.SitePath(site, canonical: false),
            hostPolicy.WildcardEnabled && hostPolicy.BaseUrl is not null ? $".{hostPolicy.BaseUrl.Host}" : null,
            hostPolicy.WildcardEnabled,
            SiteCspPolicy.Parse(site.CspPolicyJson),
            site.OwnerUserId, ownerDisplayName,
            CanManage: role >= WorkspaceRole.Admin,
            IsOwner: role == WorkspaceRole.Owner,
            CanDelete: role == WorkspaceRole.Owner,
            CanManageVisibility: role == WorkspaceRole.Owner,
            CanManageDomainAndCsp: role == WorkspaceRole.Owner);

    private sealed record SiteView(Guid Id, string Title, string Description, string[] Tags, long MetadataVersion,
        bool IsPublic, bool PublicLinksOnly, Guid? CurrentReleaseId, WorkspaceRole Role,
        string? CustomSubdomain, bool CustomSubdomainActive, string? SiteUrl, string? DefaultSiteUrl,
        string? WildcardDomainSuffix, bool WildcardEnabled, SiteCspPolicy CspPolicy,
        Guid OwnerUserId, string OwnerDisplayName, bool CanManage, bool IsOwner,
        bool CanDelete, bool CanManageVisibility, bool CanManageDomainAndCsp)
    {
        public bool HasAgentInstructions { get; init; }
        public bool CanEditAgentInstructions { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateTimeOffset? AgentInstructionsUpdatedAt { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public AgentInstructionDocument? AgentInstructions { get; init; }
    }

    public sealed record CreateSite([Required] string Title);
    public sealed record SiteMetadataRequest(string? Title, string? Description, string[]? Tags);
    public sealed record VisibilityRequest(bool IsPublic, bool RevokePublicLinks = false);
    public sealed record CustomSubdomainRequest(string? Subdomain);
    public sealed record SiteCspPolicyRequest(bool AllowWasm, bool AllowWorkers, bool AllowSelfFrames,
        string[]? ScriptOrigins, string[]? ConnectOrigins);
}
