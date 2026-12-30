using System.ComponentModel;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Serialization;
using Cairn.Server.Identity;
using Cairn.Server.AgentInstructions;
using Cairn.Server.Data;
using Cairn.Server.Files;
using Cairn.Server.Indexing;
using Cairn.Server.Sites;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;

namespace Cairn.Server.Mcp;

[McpServerToolType]
public sealed class SiteTools(
    CairnDbContext db,
    SiteHostPolicy hostPolicy,
    IImmutableBlobStore blobs,
    IConfiguration configuration,
    TimeProvider clock,
    IOptions<SiteUploadOptions> uploadOptions,
    SiteUploadBudget stagingBudget,
    IStagingDiskSpaceProbe diskSpaceProbe,
    ResourceAgentInstructionService instructions,
    McpRequestContext ctx,
    LocalIndexWakeupBus? wakeupBus = null,
    SearchDocumentWriter? searchDocs = null)
{
    private SearchDocumentWriter SearchDocs => searchDocs ?? new SearchDocumentWriter(db, CjkBigramSearchTokenizer.Default);
    private const long MaxInlineZipUploadBytes = 10L * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    [McpServerTool(Name = "site_list", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("List static HTML sites owned by the workspace owner along with access level and release info.")]
    public async Task<IReadOnlyList<SiteSummaryDto>> List(CancellationToken cancellationToken = default)
    {
        var userId = ctx.RequireAuthorizationSubject();
        var candidateIds = await ctx.EffectiveReadableSites()
            .OrderByDescending(item => item.CreatedAt)
            .Select(item => item.Id)
            .ToListAsync(cancellationToken);

        var result = new List<SiteSummaryDto>();
        foreach (var siteId in candidateIds)
        {
            var (site, role) = await ctx.ResolveSiteAsync(siteId, cancellationToken);
            if (site is not null && role >= WorkspaceRole.ReadOnly)
            {
                result.Add(ToSummary(site, role));
            }
        }
        var summaries = await instructions.SummariesAsync(AgentResourceKind.Site,
            result.Select(item => item.SiteId).ToArray(), userId, browser: false, cancellationToken);
        ctx.RecordAuditResult("site", null, count: result.Count);
        return result.Select(item => item with
        {
            HasAgentInstructions = summaries.GetValueOrDefault(item.SiteId)?.HasContent == true,
            AgentInstructionsUpdatedAt = summaries.GetValueOrDefault(item.SiteId)?.UpdatedAt
        }).ToArray();
    }

    [McpServerTool(Name = "site_get", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Get site metadata, CAS 'metadataVersionTag' ('mN'), 'currentReleaseId', release history, and (for owners) access/public links.")]
    public async Task<SiteDetailDto> Get(
        [Description("Site GUID.")] Guid siteId,
        CancellationToken cancellationToken = default)
    {
        var (site, role) = await RequireSiteAccessAsync(siteId, WorkspaceRole.ReadOnly, cancellationToken);

        var rawReleases = await db.SiteReleases.AsNoTracking()
            .Where(item => item.SiteId == siteId)
            .OrderByDescending(item => item.CreatedAt)
            .Take(50)
            .Select(item => new
            {
                item.Id,
                item.AuthorUserId,
                item.CreatedAt,
                FileCount = db.SiteAssets.Count(asset => asset.SiteReleaseId == item.Id)
            })
            .ToListAsync(cancellationToken);

        var authorIds = rawReleases.Select(item => item.AuthorUserId).Distinct().ToList();
        var authors = authorIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Owners.AsNoTracking()
                .Where(item => authorIds.Contains(item.Id))
                .ToDictionaryAsync(item => item.Id, _ => LocalOwner.Name, cancellationToken);

        var releases = rawReleases
            .Select(item => new SiteReleaseSummaryDto(
                item.Id,
                item.Id == site.CurrentReleaseId,
                authors.GetValueOrDefault(item.AuthorUserId, string.Empty),
                item.CreatedAt,
                item.FileCount))
            .ToList();

        var rawLinks = await db.SitePublicLinks.AsNoTracking().Where(link => link.SiteId == siteId)
            .OrderByDescending(link => link.CreatedAt).ToListAsync(cancellationToken);
        var links = rawLinks.Select(ToPublicLinkDto).ToArray();

        var rule = await instructions.GetVisibleAsync(AgentResourceKind.Site, siteId, ctx.RequireAuthorizationSubject(), browser: false, cancellationToken);
        ctx.RecordAuditResult("site", siteId, count: 1);
        return new SiteDetailDto(
            site.Id,
            site.Title,
            site.Description,
            site.Tags,
            site.MetadataVersion,
            $"m{site.MetadataVersion}",
            site.IsPublic,
            site.PublicLinksOnly,
            site.CurrentReleaseId,
            FormatRole(role),
            BuildSiteUrl(site),
            site.CreatedAt,
            releases,
            links)
        {
            HasAgentInstructions = rule?.HasContent == true,
            AgentInstructions = rule is null ? null : rule with { IfMatch = rule.Etag },
            CustomSubdomain = site.CustomSubdomain,
            CustomSubdomainActive = !string.IsNullOrWhiteSpace(site.CustomSubdomain)
                && site.IsPublic && !site.PublicLinksOnly,
            CspPolicy = SiteCspPolicy.Parse(site.CspPolicyJson)
        };
    }

    [McpServerTool(Name = "site_create", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Create a new static site owned by the current user.")]
    public async Task<SiteSummaryDto> Create(
        [Description("Site title (1-200 chars).")] string title,
        [Description("Optional site description.")] string? description = null,
        [Description("Optional metadata tags.")] string[]? tags = null,
        CancellationToken cancellationToken = default)
    {
        var cleanTitle = title.Trim();
        if (cleanTitle.Length is < 1 or > 200)
        {
            throw McpToolException.Validation("Site title must be between 1 and 200 characters.");
        }

        var validated = HumanMetadata.Validate(description, tags ?? [])
            ?? throw McpToolException.Validation("Invalid site description or tags.");

        var site = new Site
        {
            OwnerUserId = ctx.RequireAuthorizationSubject(),
            Title = cleanTitle,
            Description = validated.Description,
            Tags = validated.Tags,
            CreatedAt = clock.GetUtcNow()
        };
        await SearchDocumentWriter.ExecuteAtomicAsync(db, async ct =>
        {
            await SiteLexicalIndexWorker.LockSiteAsync(db, site.Id, ct);
            db.Sites.Add(site);
            await db.SaveChangesAsync(ct);
            await SearchDocs.UpsertSiteAsync(site.Id, ct);
        }, cancellationToken);
        return ToSummary(site, WorkspaceRole.Owner);
    }

    [McpServerTool(Name = "site_update", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Update site metadata, visibility, custom subdomain, per-site CSP policy (with CAS 'ifMatch'),. Actions: 'metadata', 'visibility', 'custom_subdomain', 'csp_policy'.")]
    public async Task<SiteUpdateResultDto> Update(
        [Description("Site GUID.")] Guid siteId,
        [Description("Owner write action: 'metadata' | 'visibility' | 'custom_subdomain' | 'csp_policy'.")]
        string action = "metadata",
        [Description("For 'metadata', 'custom_subdomain', 'csp_policy' (and optional for 'visibility'): current 'metadataVersionTag' (e.g. 'm0') or number from 'site_get'.")]
        string? ifMatch = null,
        [Description("For 'metadata': new site title (defaults to existing title).")] string? title = null,
        [Description("For 'metadata': updated description (defaults to existing).")] string? description = null,
        [Description("For 'metadata': updated tags (defaults to existing).")] string[]? tags = null,
        [Description("For 'visibility': true for public, false for private.")] bool? isPublic = null,
        [Description("For 'visibility': set true to revoke active public links and switch directly to public.")] bool? revokePublicLinks = null,
        [Description("For 'custom_subdomain': lowercase 3-63 char subdomain label under *.sites domain.")] string? customSubdomain = null,
        [Description("For 'custom_subdomain': set true to clear the site's custom subdomain (enters 30-day cooldown).")] bool? clearCustomSubdomain = null,
        [Description("For 'csp_policy': allow 'wasm-unsafe-eval' and same-origin fetch.")] bool? allowWasm = null,
        [Description("For 'csp_policy': allow 'self' and blob: Web Workers.")] bool? allowWorkers = null,
        [Description("For 'csp_policy': allow same-origin iframe embedding ('self').")] bool? allowSelfFrames = null,
        [Description("For 'csp_policy': allowed HTTPS origins for script-src.")] string[]? scriptOrigins = null,
        [Description("For 'csp_policy': allowed HTTPS origins for connect-src.")] string[]? connectOrigins = null,
        CancellationToken cancellationToken = default)
    {
        var normalizedAction = action.Trim().ToLowerInvariant();
        if (normalizedAction == "metadata")
        {
            var (site, _) = await RequireSiteAccessAsync(siteId, WorkspaceRole.Admin, cancellationToken);
            var nextTitle = (title ?? site.Title).Trim();
            var validated = HumanMetadata.Validate(description ?? site.Description, tags ?? site.Tags);
            if (nextTitle.Length is < 1 or > 200 || validated is null)
            {
                throw McpToolException.Validation("Invalid site title, description, or tags.");
            }

            var expectedVersion = McpRequestContext.ParseVersionMatch(ifMatch, 'm', site.MetadataVersion, "site metadata");
            var changed = await SearchDocumentWriter.ExecuteAtomicAsync(db, async ct =>
            {
                await SiteLexicalIndexWorker.LockSiteAsync(db, siteId, ct);
                var updated = await SiteAccessService.OwnedBy(db, ctx.RequireAuthorizationSubject())
                    .Where(item => item.Id == siteId && item.MetadataVersion == expectedVersion)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(item => item.Title, nextTitle)
                        .SetProperty(item => item.Description, validated.Value.Description)
                        .SetProperty(item => item.Tags, validated.Value.Tags)
                        .SetProperty(item => item.MetadataVersion, item => item.MetadataVersion + 1), ct);
                if (updated == 1)
                    await SearchDocs.UpsertSiteAsync(siteId, ct);
                return updated;
            }, cancellationToken);
            if (changed != 1)
            {
                var latest = await db.Sites.AsNoTracking()
                    .Where(item => item.Id == siteId)
                    .Select(item => (long?)item.MetadataVersion)
                    .SingleOrDefaultAsync(cancellationToken);
                throw McpToolException.RevisionConflict("Site metadata changed concurrently.", currentVersion: latest);
            }

            var nextVersion = expectedVersion + 1;
            return new SiteUpdateResultDto(siteId, normalizedAction, nextVersion, $"m{nextVersion}", site.IsPublic, "updated");
        }

        var ownedSite = await RequireSiteOwnerAsync(siteId, cancellationToken);

        switch (normalizedAction)
        {
            case "visibility":
            {
                var nextPublic = isPublic ?? throw McpToolException.Validation("'isPublic' is required for 'visibility' action.");
                var expectedVersion = string.IsNullOrWhiteSpace(ifMatch)
                    ? ownedSite.MetadataVersion
                    : McpRequestContext.ParseVersionMatch(ifMatch, 'm', ownedSite.MetadataVersion, "site metadata");
                if (nextPublic && ownedSite.PublicLinksOnly && revokePublicLinks != true)
                {
                    throw McpToolException.Conflict(
                        "use_public_links",
                        "Site is configured for public-link-only access; manage access with 'site_public_link_manage' or pass revokePublicLinks=true.");
                }

                await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
                var changed = await SiteAccessService.OwnedBy(db, ctx.RequireAuthorizationSubject())
                    .Where(item => item.Id == siteId && item.MetadataVersion == expectedVersion)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(item => item.IsPublic, nextPublic)
                        .SetProperty(item => item.PublicLinksOnly, false)
                        .SetProperty(item => item.SharingGeneration, item => item.SharingGeneration + 1)
                        .SetProperty(item => item.MetadataVersion, item => item.MetadataVersion + 1),
                        cancellationToken);
                if (changed != 1)
                {
                    var latest = await db.Sites.AsNoTracking().Where(item => item.Id == siteId)
                        .Select(item => (long?)item.MetadataVersion).SingleOrDefaultAsync(cancellationToken);
                    throw McpToolException.RevisionConflict("Site metadata changed concurrently.", currentVersion: latest);
                }
                if (!nextPublic || (nextPublic && ownedSite.PublicLinksOnly && revokePublicLinks == true))
                {
                    await db.SitePublicLinks
                        .Where(link => link.SiteId == siteId && link.RevokedAt == null)
                        .ExecuteUpdateAsync(setters => setters.SetProperty(link => link.RevokedAt, clock.GetUtcNow()), cancellationToken);
                }
                await tx.CommitAsync(cancellationToken);
                var nextVer = expectedVersion + 1;
                var updatedCopy = new Site
                {
                    Id = ownedSite.Id,
                    IsPublic = nextPublic,
                    PublicLinksOnly = false,
                    CustomSubdomain = ownedSite.CustomSubdomain
                };
                return new SiteUpdateResultDto(siteId, normalizedAction, nextVer, $"m{nextVer}", nextPublic, "updated")
                {
                    CustomSubdomain = ownedSite.CustomSubdomain,
                    CustomSubdomainActive = !string.IsNullOrWhiteSpace(ownedSite.CustomSubdomain) && nextPublic,
                    SiteUrl = BuildSiteUrl(updatedCopy)
                };
            }

            case "custom_subdomain":
            {
                var expectedVersion = McpRequestContext.ParseVersionMatch(ifMatch, 'm', ownedSite.MetadataVersion, "site metadata");
                var targetSubdomain = clearCustomSubdomain == true ? null : customSubdomain;
                if (clearCustomSubdomain != true && string.IsNullOrWhiteSpace(targetSubdomain))
                {
                    throw McpToolException.Validation("Specify 'customSubdomain' or set 'clearCustomSubdomain: true'.");
                }

                var (error, updatedSubdomain) = await SiteDomainGovernance.SetCustomSubdomainAsync(
                    db, ownedSite, expectedVersion, targetSubdomain, ctx.RequireAuthorizationSubject(), hostPolicy, clock.GetUtcNow(), cancellationToken);
                if (error is not null)
                {
                    throw error.StatusCode switch
                    {
                        412 => McpToolException.RevisionConflict(error.Message),
                        409 => McpToolException.Conflict(error.ErrorCode, error.Message),
                        _ => McpToolException.Validation(error.Message, errorCode: error.ErrorCode)
                    };
                }
                var nextVer = expectedVersion + 1;
                var updatedCopy = new Site
                {
                    Id = ownedSite.Id,
                    IsPublic = ownedSite.IsPublic,
                    PublicLinksOnly = ownedSite.PublicLinksOnly,
                    CustomSubdomain = updatedSubdomain
                };
                return new SiteUpdateResultDto(siteId, normalizedAction, nextVer, $"m{nextVer}", ownedSite.IsPublic,
                    updatedSubdomain is null ? "cleared" : "updated")
                {
                    CustomSubdomain = updatedSubdomain,
                    CustomSubdomainActive = !string.IsNullOrWhiteSpace(updatedSubdomain) && ownedSite.IsPublic && !ownedSite.PublicLinksOnly,
                    SiteUrl = BuildSiteUrl(updatedCopy)
                };
            }

            case "csp_policy":
            {
                var expectedVersion = McpRequestContext.ParseVersionMatch(ifMatch, 'm', ownedSite.MetadataVersion, "site metadata");
                var current = SiteCspPolicy.Parse(ownedSite.CspPolicyJson);
                var input = new SiteCspPolicy(
                    allowWasm ?? current.AllowWasm,
                    allowWorkers ?? current.AllowWorkers,
                    allowSelfFrames ?? current.AllowSelfFrames,
                    scriptOrigins ?? current.ScriptOrigins,
                    connectOrigins ?? current.ConnectOrigins);
                var (error, policy) = await SiteDomainGovernance.SetCspPolicyAsync(
                    db, ownedSite, expectedVersion, input, configuration, cancellationToken);
                if (error is not null)
                {
                    throw error.StatusCode switch
                    {
                        412 => McpToolException.RevisionConflict(error.Message),
                        409 => McpToolException.Conflict(error.ErrorCode, error.Message),
                        _ => McpToolException.Validation(error.Message, errorCode: error.ErrorCode)
                    };
                }
                var nextVer = expectedVersion + 1;
                return new SiteUpdateResultDto(siteId, normalizedAction, nextVer, $"m{nextVer}", ownedSite.IsPublic, "updated")
                {
                    CspPolicy = policy
                };
            }

            default:
                throw McpToolException.Validation("Invalid 'action'. Allowed: 'metadata', 'visibility', 'custom_subdomain', 'csp_policy'.");
        }
    }

    [McpServerTool(Name = "site_delete", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("Permanently delete a site owned by the current user with CAS 'ifMatch' on 'metadataVersion'.")]
    public async Task<SiteDeletedDto> Delete(
        [Description("Site GUID.")] Guid siteId,
        [Description("Current 'metadataVersionTag' (e.g. 'm0') or number from 'site_get'.")] string ifMatch,
        CancellationToken cancellationToken = default)
    {
        var site = await RequireSiteOwnerAsync(siteId, cancellationToken);
        var expectedVersion = McpRequestContext.ParseVersionMatch(ifMatch, 'm', site.MetadataVersion, "site metadata");

        var blobKeys = await db.SiteAssets.AsNoTracking()
            .Where(asset => db.SiteReleases.Any(rel => rel.Id == asset.SiteReleaseId && rel.SiteId == siteId))
            .Select(asset => asset.BlobKey)
            .ToListAsync(cancellationToken);

        await using var deleteTx = await db.Database.BeginTransactionAsync(cancellationToken);
        await SiteLexicalIndexWorker.LockSiteAsync(db, siteId, cancellationToken);
        var deleted = await SiteAccessService.OwnedBy(db, ctx.RequireAuthorizationSubject())
            .Where(item => item.Id == siteId && item.MetadataVersion == expectedVersion)
            .ExecuteDeleteAsync(cancellationToken);
        if (deleted != 1)
        {
            var latest = await db.Sites.AsNoTracking()
                .Where(item => item.Id == siteId)
                .Select(item => (long?)item.MetadataVersion)
                .SingleOrDefaultAsync(cancellationToken);
            if (latest is null)
            {
                throw McpToolException.NotFound("Site was not found or already deleted.");
            }
            throw McpToolException.RevisionConflict("Site metadata changed concurrently.", currentVersion: latest);
        }
        await SiteDomainGovernance.UpsertReservationAsync(
            db, site.CustomSubdomain, siteId: null, ctx.RequireAuthorizationSubject(), clock.GetUtcNow(), cancellationToken);
        await SearchDocs.DeleteSiteAsync(siteId, cancellationToken);
        await deleteTx.CommitAsync(cancellationToken);

        foreach (var key in blobKeys)
        {
            await blobs.DeleteAsync(key, CancellationToken.None);
        }

        return new SiteDeletedDto(siteId, blobKeys.Count, "deleted");
    }

    [McpServerTool(Name = "site_publish", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Publish a new static site release using 'htmlContent' (single page), structured 'files[]' array (must include 'index.html'), or 'zipBase64' (<= 10 MiB ZIP). Uses CAS 'createFirstRelease: true' or 'ifMatch' matching 'currentReleaseId'.")]
    public async Task<SitePublishResultDto> Publish(
        [Description("Site GUID.")] Guid siteId,
        [Description("Single HTML page published as index.html (mutually exclusive with 'files' and 'zipBase64').")]
        string? htmlContent = null,
        [Description("Multi-file site bundle entries (must include 'index.html'). Mutually exclusive with 'htmlContent' and 'zipBase64'.")]
        IReadOnlyList<SitePublishFileInput>? files = null,
        [Description("Base64-encoded ZIP package (decoded size <= 10 MiB). Mutually exclusive with 'htmlContent' and 'files'.")]
        string? zipBase64 = null,
        [Description("Set true ONLY when publishing the site's very first release ('currentReleaseId' is null).")]
        bool createFirstRelease = false,
        [Description("Current 'currentReleaseId' GUID from 'site_get' (required when site already has a release).")]
        string? ifMatch = null,
        CancellationToken cancellationToken = default)
    {
        var (site, _) = await RequireSiteAccessAsync(siteId, WorkspaceRole.ReadWrite, cancellationToken);

        if (site.CurrentReleaseId is null)
        {
            if (!createFirstRelease)
            {
                throw McpToolException.PreconditionRequired(
                    "First site publish requires 'createFirstRelease: true'.",
                    hint: "Inspect 'site_get' first; if 'currentReleaseId' is null pass createFirstRelease=true.");
            }
        }
        else
        {
            McpRequestContext.ParseRevisionMatch(
                ifMatch, site.CurrentReleaseId, "Call 'site_get' to obtain the current 'currentReleaseId' before publishing.");
        }

        var modeCount = (htmlContent is not null ? 1 : 0)
            + (files is not null ? 1 : 0)
            + (zipBase64 is not null ? 1 : 0);
        if (modeCount != 1)
        {
            throw McpToolException.Validation("Provide exactly one of 'htmlContent', 'files', or 'zipBase64'.");
        }

        var limits = uploadOptions.Value.Normalized();
        var blobRoot = configuration["Blob:RootPath"]
            ?? throw new InvalidOperationException("Blob:RootPath is required.");

        byte[] uploadBytes;
        string packageContentType;
        if (htmlContent is not null)
        {
            if (htmlContent.Length == 0)
            {
                throw McpToolException.Validation("'htmlContent' cannot be empty.");
            }
            uploadBytes = StrictUtf8NoBom.GetBytes(htmlContent);
            packageContentType = "text/html";
        }
        else if (zipBase64 is not null)
        {
            try
            {
                uploadBytes = Convert.FromBase64String(zipBase64);
            }
            catch (FormatException)
            {
                throw McpToolException.Validation("'zipBase64' is not valid Base64.");
            }
            if (uploadBytes.Length == 0)
            {
                throw McpToolException.Validation("'zipBase64' decoded to 0 bytes.");
            }
            var maxZip = Math.Min(MaxInlineZipUploadBytes, limits.MaxInputBytes);
            if (uploadBytes.Length > maxZip)
            {
                throw McpToolException.PayloadTooLarge($"Decoded ZIP package ({uploadBytes.Length} bytes) exceeds the {maxZip} byte MCP limit.");
            }
            packageContentType = "application/zip";
        }
        else
        {
            uploadBytes = BuildZipFromFiles(files!, limits);
            packageContentType = "application/zip";
        }

        if (uploadBytes.Length > limits.MaxInputBytes)
        {
            throw McpToolException.PayloadTooLarge($"Site upload ({uploadBytes.Length} bytes) exceeds MaxInputBytes.");
        }

        var reserve = uploadBytes.Length;
        if (!await stagingBudget.TryAcquireAsync(reserve, cancellationToken))
        {
            throw McpToolException.TooManyRequests("upload_staging_busy", "Upload staging budget is temporarily busy; retry shortly.");
        }

        try
        {
            if (limits.MinFreeDiskBytes > 0
                && diskSpaceProbe.GetAvailableFreeSpace(blobRoot) is long availableBytes
                && availableBytes < limits.MinFreeDiskBytes)
            {
                throw McpToolException.ServiceUnavailable("Insufficient staging storage to publish site release.");
            }

            var stagingDirectory = Path.Combine(blobRoot, ".upload-staging", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stagingDirectory);
            try
            {
                var uploadPath = Path.Combine(stagingDirectory, "upload");
                await File.WriteAllBytesAsync(uploadPath, uploadBytes, cancellationToken);

                var (assets, packageError) = await SitePackageReader.ReadAsync(
                    packageContentType, uploadPath, stagingDirectory, limits.ToPackageLimits(), cancellationToken);
                if (assets is null)
                {
                    if (packageError is "upload_too_large" or "expanded_entry_too_large" or "expanded_total_too_large")
                    {
                        throw McpToolException.PayloadTooLarge($"Site package rejected: {packageError}.");
                    }
                    throw McpToolException.UnsupportedFormat(packageError ?? "invalid_package", $"Site package validation failed: {packageError}.");
                }

                var release = new SiteRelease
                {
                    SiteId = siteId,
                    AuthorUserId = ctx.RequireAuthorizationSubject(),
                    CreatedAt = clock.GetUtcNow()
                };
                var stored = new List<SiteAsset>();
                var committed = false;
                try
                {
                    foreach (var asset in assets)
                    {
                        var record = new SiteAsset
                        {
                            SiteReleaseId = release.Id,
                            Path = asset.Path,
                            NormalizedPath = asset.Path.Normalize(NormalizationForm.FormC).ToUpperInvariant(),
                            ContentType = asset.ContentType,
                            Length = asset.Length,
                            Sha256 = asset.Sha256
                        };
                        record.BlobKey = $"site/{siteId:N}/{release.Id:N}/{record.Id:N}";
                        await using var source = new FileStream(asset.StagedPath, FileMode.Open, FileAccess.Read,
                            FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
                        await blobs.PutAsync(record.BlobKey, source, cancellationToken);
                        stored.Add(record);
                    }

                    await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                    await SiteLexicalIndexWorker.LockSiteAsync(db, siteId, cancellationToken);
                    var locked = await SitePublicLinkAccess.LockSiteAsync(db, siteId, cancellationToken);
                    if (locked is null)
                    {
                        throw McpToolException.NotFound("Site not found or access denied.");
                    }
                    var livePublishRole = await ctx.RecheckSiteWriteRoleAsync(locked, cancellationToken);
                    if (livePublishRole < WorkspaceRole.ReadWrite)
                    {
                        throw McpToolException.Forbidden("Owner write permission is required for this site.");
                    }
                    db.SiteReleases.Add(release);
                    db.SiteAssets.AddRange(stored);
                    await db.SaveChangesAsync(cancellationToken);

                    var changed = await db.Sites
                        .Where(item => item.Id == siteId && item.CurrentReleaseId == site.CurrentReleaseId)
                        .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.CurrentReleaseId, release.Id), cancellationToken);
                    if (changed != 1)
                    {
                        var latest = await db.Sites.AsNoTracking()
                            .Where(item => item.Id == siteId)
                            .Select(item => item.CurrentReleaseId)
                            .SingleOrDefaultAsync(cancellationToken);
                        throw McpToolException.RevisionConflict("Site release changed concurrently during publish.", currentRevisionId: latest);
                    }

                    var quietPeriod = IndexChangePolicy.QuietPeriod(configuration);
                    await SiteIndexQueue.EnqueueAsync(
                        db, siteId, release.Id, clock.GetUtcNow(), quietPeriod, cancellationToken);
                    await Vault.ConsumerWork.Stamp(db, siteId, release.Id, null, cancellationToken);
                    await SearchDocs.UpsertSiteAsync(siteId, cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    committed = true;
                    wakeupBus?.WakeIfImmediate(IndexWakeupLane.SiteFast, quietPeriod);

                    return new SitePublishResultDto(
                        siteId,
                        release.Id,
                        stored.Count,
                        stored.Sum(item => item.Length),
                        BuildSiteUrl(site),
                        release.CreatedAt);
                }
                finally
                {
                    if (!committed)
                    {
                        foreach (var asset in stored)
                        {
                            await blobs.DeleteAsync(asset.BlobKey, CancellationToken.None);
                        }
                    }
                }
            }
            finally
            {
                try
                {
                    if (Directory.Exists(stagingDirectory))
                    {
                        Directory.Delete(stagingDirectory, recursive: true);
                    }
                }
                catch (IOException)
                {
                }
            }
        }
        finally
        {
            stagingBudget.Release(reserve);
        }
    }

    [McpServerTool(Name = "site_restore_release", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("Roll back or switch the active release of a site using CAS 'ifMatch' on 'currentReleaseId'.")]
    public async Task<SiteReleaseRestoredDto> RestoreRelease(
        [Description("Site GUID.")] Guid siteId,
        [Description("Target historical release GUID to make active.")] Guid releaseId,
        [Description("Current 'currentReleaseId' GUID from 'site_get' for CAS check.")] string ifMatch,
        CancellationToken cancellationToken = default)
    {
        var (site, _) = await RequireSiteAccessAsync(siteId, WorkspaceRole.ReadWrite, cancellationToken);
        if (site.CurrentReleaseId is null)
        {
            throw McpToolException.Conflict("no_release", "Site does not have any active release to restore from.");
        }

        McpRequestContext.ParseRevisionMatch(
            ifMatch, site.CurrentReleaseId, "Call 'site_get' to obtain the current 'currentReleaseId'.");

        if (!await db.SiteReleases.AnyAsync(item => item.Id == releaseId && item.SiteId == siteId, cancellationToken))
        {
            throw McpToolException.NotFound("Target release was not found on this site.");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await SiteLexicalIndexWorker.LockSiteAsync(db, siteId, cancellationToken);
        var locked = await SitePublicLinkAccess.LockSiteAsync(db, siteId, cancellationToken);
        if (locked is null)
        {
            throw McpToolException.NotFound("Site not found or access denied.");
        }
        var liveRestoreRole = await ctx.RecheckSiteWriteRoleAsync(locked, cancellationToken);
        if (liveRestoreRole < WorkspaceRole.ReadWrite)
        {
            throw McpToolException.Forbidden("Owner write permission is required for this site.");
        }
        var changed = await db.Sites
            .Where(item => item.Id == siteId && item.CurrentReleaseId == site.CurrentReleaseId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.CurrentReleaseId, releaseId), cancellationToken);
        if (changed != 1)
        {
            var latest = await db.Sites.AsNoTracking()
                .Where(item => item.Id == siteId)
                .Select(item => item.CurrentReleaseId)
                .SingleOrDefaultAsync(cancellationToken);
            throw McpToolException.RevisionConflict("Site release changed concurrently during rollback.", currentRevisionId: latest);
        }

        var quietPeriod = IndexChangePolicy.QuietPeriod(configuration);
        await SiteIndexQueue.EnqueueAsync(
            db, siteId, releaseId, clock.GetUtcNow(), quietPeriod, cancellationToken);
        await db.Set<Vault.ConsumerWork>().Where(w => w.ResourceId == siteId).ExecuteDeleteAsync(cancellationToken);
        await SearchDocs.UpsertSiteAsync(siteId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        wakeupBus?.WakeIfImmediate(IndexWakeupLane.SiteFast, quietPeriod);

        return new SiteReleaseRestoredDto(siteId, releaseId, BuildSiteUrl(site), "restored");
    }

    [McpServerTool(Name = "site_public_link_manage", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Manage site public share links (owner write scope). Actions: 'enable', 'disable', 'create', 'revoke'.")]
    public async Task<SitePublicLinkActionResultDto> ManagePublicLinks(
        [Description("Site GUID.")] Guid siteId,
        [Description("Action: 'enable' | 'disable' | 'create' | 'revoke'.")] string action,
        [Description("Optional 6-64 char access code for 'enable' or 'create'.")] string? accessCode = null,
        [Description("Optional expiration in hours (1-720) for 'enable' or 'create'.")] int? durationHours = null,
        [Description("Required link GUID for 'revoke'.")] Guid? linkId = null,
        CancellationToken cancellationToken = default)
    {
        var (initialSite, _) = await RequireSiteAccessAsync(siteId, WorkspaceRole.Admin, cancellationToken);
        var normalizedAction = action.Trim().ToLowerInvariant();

        if (normalizedAction is "disable" or "disable_public_links")
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var locked = await SitePublicLinkAccess.LockSiteAsync(db, siteId, cancellationToken);
            if (locked is null)
            {
                throw McpToolException.NotFound("Site not found or access denied.");
            }
            var liveRole = await ctx.RecheckSiteWriteRoleAsync(locked, cancellationToken);
            if (liveRole < WorkspaceRole.Admin)
            {
                throw McpToolException.Forbidden("Owner write permission is required for this site.");
            }
            if (locked.IsPublic && !locked.PublicLinksOnly && liveRole < WorkspaceRole.Owner)
            {
                throw McpToolException.Forbidden("Only the site owner can change direct-public visibility.", errorCode: "owner_only");
            }
            await SitePublicLinkAccess.ApplyTransitionAsync(db, clock, locked, enabled: false, newLink: null, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new SitePublicLinkActionResultDto(siteId, "disable", false, false, null);
        }

        if (normalizedAction is "revoke" or "revoke_link")
        {
            var targetLinkId = linkId ?? throw McpToolException.Validation("'linkId' is required for 'revoke'.");
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var lockedRevoke = await SitePublicLinkAccess.LockSiteAsync(db, siteId, cancellationToken);
            if (lockedRevoke is null)
            {
                throw McpToolException.NotFound("Site not found or access denied.");
            }
            var liveRevokeRole = await ctx.RecheckSiteWriteRoleAsync(lockedRevoke, cancellationToken);
            if (liveRevokeRole < WorkspaceRole.Admin)
            {
                throw McpToolException.Forbidden("Owner write permission is required for this site.");
            }
            var changed = await db.SitePublicLinks
                .Where(link => link.Id == targetLinkId && link.SiteId == siteId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(link => link.RevokedAt, clock.GetUtcNow()), cancellationToken);
            if (changed != 1)
            {
                throw McpToolException.NotFound("Site public link was not found.");
            }
            await transaction.CommitAsync(cancellationToken);
            return new SitePublicLinkActionResultDto(siteId, "revoke", lockedRevoke.IsPublic, lockedRevoke.PublicLinksOnly, null);
        }

        if ((accessCode is not null && accessCode.Length is < 6 or > 64)
            || (durationHours is not null && durationHours is < 1 or > 720))
        {
            throw McpToolException.Validation("'accessCode' must be 6-64 chars (when provided) and 'durationHours' must be 1-720.");
        }

        if (normalizedAction is "enable" or "enable_public_links")
        {
            var newLink = BuildNewLink(siteId, accessCode, durationHours);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var locked = await SitePublicLinkAccess.LockSiteAsync(db, siteId, cancellationToken);
            if (locked is null)
            {
                throw McpToolException.NotFound("Site not found or access denied.");
            }
            var liveRole = await ctx.RecheckSiteWriteRoleAsync(locked, cancellationToken);
            if (liveRole < WorkspaceRole.Admin)
            {
                throw McpToolException.Forbidden("Owner write permission is required for this site.");
            }
            if (locked.IsPublic && !locked.PublicLinksOnly && liveRole < WorkspaceRole.Owner)
            {
                throw McpToolException.Forbidden("Only the site owner can change direct-public visibility.", errorCode: "owner_only");
            }
            await SitePublicLinkAccess.ApplyTransitionAsync(db, clock, locked, enabled: true, newLink, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new SitePublicLinkActionResultDto(siteId, "enable", true, true, ToPublicLinkDto(newLink));
        }

        if (normalizedAction is "create" or "create_link")
        {
            // Bind the issuance to the sharing epoch observed during the unlocked pre-check. The
            // locked write below refuses an epoch that crossed a disable/re-enable cycle.
            var expectedGeneration = initialSite.SharingGeneration;
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var locked = await SitePublicLinkAccess.LockSiteAsync(db, siteId, cancellationToken);
            if (locked is null)
            {
                throw McpToolException.NotFound("Site not found or access denied.");
            }
            var liveCreateRole = await ctx.RecheckSiteWriteRoleAsync(locked, cancellationToken);
            if (liveCreateRole < WorkspaceRole.Admin)
            {
                throw McpToolException.Forbidden("Owner write permission is required for this site.");
            }
            if (!locked.IsPublic || !locked.PublicLinksOnly)
            {
                throw McpToolException.Conflict(
                    "public_links_not_enabled",
                    "Public-link sharing is disabled on this site; call action='enable' first.");
            }
            if (locked.SharingGeneration != expectedGeneration)
            {
                throw McpToolException.Conflict(
                    "sharing_changed",
                    "Public-link sharing changed while the link was being issued; retry the request.");
            }
            var newLink = BuildNewLink(siteId, accessCode, durationHours);
            db.SitePublicLinks.Add(newLink);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new SitePublicLinkActionResultDto(siteId, "create", true, true, ToPublicLinkDto(newLink));
        }

        throw McpToolException.Validation("Invalid 'action'. Allowed: 'enable', 'disable', 'create', 'revoke'.");
    }

    private async Task<(Site Site, WorkspaceRole Role)> RequireSiteAccessAsync(
        Guid siteId,
        WorkspaceRole minRole,
        CancellationToken cancellationToken)
    {
        var (site, role) = await ctx.ResolveSiteAsync(siteId, cancellationToken);
        if (site is null || role < WorkspaceRole.ReadOnly)
        {
            throw McpToolException.NotFound("Site not found or access denied.");
        }
        if (role < minRole)
        {
            throw McpToolException.Forbidden("Owner write permission is required for this site.");
        }
        return (site, role);
    }

    private async Task<Site> RequireSiteOwnerAsync(Guid siteId, CancellationToken cancellationToken)
    {
        var (site, role) = await RequireSiteAccessAsync(siteId, WorkspaceRole.ReadOnly, cancellationToken);
        if (role != WorkspaceRole.Owner)
        {
            throw McpToolException.Forbidden("Only the site owner can perform this operation.");
        }
        return site;
    }

    private byte[] BuildZipFromFiles(IReadOnlyList<SitePublishFileInput> files, SiteUploadOptions limits)
    {
        if (files.Count == 0)
        {
            throw McpToolException.Validation("'files' cannot be empty.");
        }
        if (files.Count > limits.MaxFiles)
        {
            throw McpToolException.Validation($"File count ({files.Count}) exceeds limit ({limits.MaxFiles}).");
        }

        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            long totalBytes = 0;
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
            {
                var relPath = file.Path?.Trim().TrimStart('/') ?? string.Empty;
                if (relPath.Length == 0 || !seenPaths.Add(relPath))
                {
                    throw McpToolException.Validation($"Invalid or duplicate site file path '{file.Path}'.");
                }
                if ((file.TextContent is null) == (file.Base64Content is null))
                {
                    throw McpToolException.Validation($"Specify either 'textContent' or 'base64Content' for '{relPath}'.");
                }

                byte[] entryBytes;
                if (file.TextContent is not null)
                {
                    entryBytes = StrictUtf8NoBom.GetBytes(file.TextContent);
                }
                else
                {
                    try
                    {
                        entryBytes = Convert.FromBase64String(file.Base64Content!);
                    }
                    catch (FormatException)
                    {
                        throw McpToolException.Validation($"Invalid Base64 content for '{relPath}'.");
                    }
                }

                if (entryBytes.Length > limits.MaxEntryExpandedBytes)
                {
                    throw McpToolException.PayloadTooLarge($"Entry '{relPath}' exceeds expanded file size limit.");
                }
                totalBytes += entryBytes.Length;
                if (totalBytes > limits.MaxTotalExpandedBytes)
                {
                    throw McpToolException.PayloadTooLarge("Total site bundle size exceeds limit.");
                }

                var entry = archive.CreateEntry(relPath, CompressionLevel.Fastest);
                using var entryStream = entry.Open();
                entryStream.Write(entryBytes, 0, entryBytes.Length);
            }
        }

        var zipBytes = ms.ToArray();
        var maxZip = Math.Min(MaxInlineZipUploadBytes, limits.MaxInputBytes);
        if (zipBytes.Length > maxZip)
        {
            throw McpToolException.PayloadTooLarge($"Packed ZIP size ({zipBytes.Length} bytes) exceeds the {maxZip} byte MCP limit.");
        }
        return zipBytes;
    }

    private SitePublicLink BuildNewLink(Guid siteId, string? accessCode, int? durationHours) => new()
    {
        SiteId = siteId,
        Slug = SitePublicLinkAccess.NewSlug(),
        CodeHash = SitePublicLinkAccess.HashCode(accessCode),
        CreatedAt = clock.GetUtcNow(),
        ExpiresAt = durationHours is { } hours ? clock.GetUtcNow().AddHours(hours) : null
    };

    private string? BuildSiteUrl(Site site) =>
        hostPolicy.SitePath(site);

    private SitePublicLinkDto ToPublicLinkDto(SitePublicLink link) => new(
        link.Id,
        link.CreatedAt,
        link.ExpiresAt,
        link.PausedAt,
        link.RevokedAt,
        link.CodeHash is not null,
        hostPolicy.BaseUrl is null ? $"/p/{link.Slug}" : new Uri(hostPolicy.BaseUrl, $"p/{link.Slug}").AbsoluteUri);

    private SiteSummaryDto ToSummary(Site site, WorkspaceRole role) => new(
        site.Id,
        site.Title,
        site.Description,
        site.Tags,
        site.MetadataVersion,
        $"m{site.MetadataVersion}",
        site.IsPublic,
        site.PublicLinksOnly,
        site.CurrentReleaseId,
        FormatRole(role),
        BuildSiteUrl(site),
        site.CreatedAt)
    {
        CustomSubdomain = site.CustomSubdomain,
        CustomSubdomainActive = !string.IsNullOrWhiteSpace(site.CustomSubdomain)
            && site.IsPublic && !site.PublicLinksOnly,
        CspPolicy = SiteCspPolicy.Parse(site.CspPolicyJson)
    };

    private static string FormatRole(WorkspaceRole role) => role switch
    {
        WorkspaceRole.Owner => "owner",
        WorkspaceRole.Admin => "admin",
        WorkspaceRole.ReadWrite => "readwrite",
        WorkspaceRole.ReadOnly => "readonly",
        _ => "none"
    };

    public sealed record SitePublishFileInput(
        [property: Description("Relative path inside site (e.g. 'index.html', 'assets/app.js').")] string Path,
        [property: Description("UTF-8 text content for .html/.css/.js files.")] string? TextContent = null,
        [property: Description("Base64 content for image assets (.png/.jpg/.gif/.webp).")] string? Base64Content = null);

    public sealed record SiteSummaryDto(
        Guid SiteId,
        string Title,
        string Description,
        string[] Tags,
        long MetadataVersion,
        string MetadataVersionTag,
        bool IsPublic,
        bool PublicLinksOnly,
        Guid? CurrentReleaseId,
        string Role,
        string? SiteUrl,
        DateTimeOffset CreatedAt)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? HasAgentInstructions { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateTimeOffset? AgentInstructionsUpdatedAt { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? CustomSubdomain { get; init; }
        public bool CustomSubdomainActive { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SiteCspPolicy? CspPolicy { get; init; }
    }

    public sealed record SiteReleaseSummaryDto(
        Guid ReleaseId,
        bool IsCurrent,
        string AuthorDisplayName,
        DateTimeOffset CreatedAt,
        int FileCount);

    public sealed record SitePublicLinkDto(
        Guid LinkId,
        DateTimeOffset CreatedAt,
        DateTimeOffset? ExpiresAt,
        DateTimeOffset? PausedAt,
        DateTimeOffset? RevokedAt,
        bool RequiresCode,
        string Url);

    public sealed record SiteDetailDto(
        Guid SiteId,
        string Title,
        string Description,
        string[] Tags,
        long MetadataVersion,
        string MetadataVersionTag,
        bool IsPublic,
        bool PublicLinksOnly,
        Guid? CurrentReleaseId,
        string Role,
        string? SiteUrl,
        DateTimeOffset CreatedAt,
        IReadOnlyList<SiteReleaseSummaryDto> Releases,
        IReadOnlyList<SitePublicLinkDto> PublicLinks)
    {
        public bool HasAgentInstructions { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public AgentInstructionDocument? AgentInstructions { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? CustomSubdomain { get; init; }
        public bool CustomSubdomainActive { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SiteCspPolicy? CspPolicy { get; init; }
    }

    public sealed record SiteUpdateResultDto(
        Guid SiteId,
        string Action,
        long MetadataVersion,
        string MetadataVersionTag,
        bool IsPublic,
        string Status)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? CustomSubdomain { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? CustomSubdomainActive { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? SiteUrl { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SiteCspPolicy? CspPolicy { get; init; }
    }

    public sealed record SiteDeletedDto(Guid SiteId, int DeletedBlobCount, string Status);

    public sealed record SitePublishResultDto(
        Guid SiteId,
        Guid ReleaseId,
        int FileCount,
        long TotalBytes,
        string? SiteUrl,
        DateTimeOffset CreatedAt);

    public sealed record SiteReleaseRestoredDto(Guid SiteId, Guid ReleaseId, string? SiteUrl, string Status);

    public sealed record SitePublicLinkActionResultDto(
        Guid SiteId,
        string Action,
        bool IsPublic,
        bool PublicLinksOnly,
        SitePublicLinkDto? Link);
}
