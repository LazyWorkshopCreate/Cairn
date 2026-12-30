using System.Security.Claims;
using Cairn.Server.Data;
using Cairn.Server.Files;
using Cairn.Server.Indexing;
using Cairn.Server.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Cairn.Server.Sites;

[ApiController]
[Authorize]
[Route("v1/sites/{siteId:guid}/releases")]

public sealed class SiteReleasesController(CairnDbContext db, SiteAccessService access,
    IImmutableBlobStore blobs, IConfiguration configuration, TimeProvider clock,
    IOptions<SiteUploadOptions> uploadOptions, SiteUploadBudget stagingBudget,
    IStagingDiskSpaceProbe diskSpaceProbe, LocalIndexWakeupBus? wakeupBus = null,
    SearchDocumentWriter? searchDocs = null) : ControllerBase
{
    private SearchDocumentWriter SearchDocs => searchDocs ?? new SearchDocumentWriter(db, CjkBigramSearchTokenizer.Default);
    private Guid UserId => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    [HttpGet]
    public async Task<IActionResult> List(Guid siteId, CancellationToken cancellationToken)
    {
        var (site, role) = await access.ResolveAsync(siteId, UserId, cancellationToken);
        if (site is null || role < WorkspaceRole.ReadOnly)
            return NotFound();
        var releases = await db.SiteReleases.AsNoTracking().Where(item => item.SiteId == siteId)
            .OrderByDescending(item => item.CreatedAt)
            .Select(item => new { item.Id, item.AuthorUserId, item.CreatedAt,
                fileCount = db.SiteAssets.Count(asset => asset.SiteReleaseId == item.Id) })
            .ToListAsync(cancellationToken);
        return Ok(releases);
    }

    [HttpPost]
    [DisableRequestSizeLimit]
    [Cairn.Server.Identity.BrowserAntiforgery]
    public async Task<IActionResult> Publish(Guid siteId, CancellationToken cancellationToken)
    {
        var (site, role) = await access.ResolveAsync(siteId, UserId, cancellationToken);
        if (site is null || role < WorkspaceRole.ReadOnly)
            return NotFound();
        if (role < WorkspaceRole.ReadWrite) return Forbid();
        if (site.CurrentReleaseId is null)
        {
            if (Request.Headers.IfNoneMatch.ToString() != "*") return StatusCode(428);
        }
        else
        {
            if (string.IsNullOrEmpty(Request.Headers.IfMatch)) return StatusCode(428);
            if (Request.Headers.IfMatch.ToString() != Tag(site.CurrentReleaseId.Value)) return StatusCode(412);
        }
        var limits = uploadOptions.Value.Normalized();
        if (Request.ContentLength is 0)
            return UnprocessableEntity(new { error = "upload_size" });
        if (Request.ContentLength is long declaredLength && declaredLength > limits.MaxInputBytes)
            return StatusCode(StatusCodes.Status413PayloadTooLarge, new { error = "upload_too_large" });

        var maxBodyFeature = HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (maxBodyFeature is { IsReadOnly: false })
            maxBodyFeature.MaxRequestBodySize = limits.MaxInputBytes;

        var reserve = Request.ContentLength is long knownLength
            ? Math.Min(knownLength, limits.MaxInputBytes)
            : limits.MaxInputBytes;
        if (!await stagingBudget.TryAcquireAsync(reserve, cancellationToken))
        {
            Response.Headers.RetryAfter = "5";
            return StatusCode(StatusCodes.Status429TooManyRequests, new { error = "upload_staging_busy" });
        }

        var blobRoot = configuration["Blob:RootPath"]
            ?? throw new InvalidOperationException("Blob:RootPath is required.");
        try
        {
            if (limits.MinFreeDiskBytes > 0
                && diskSpaceProbe.GetAvailableFreeSpace(blobRoot) is long availableBytes
                && availableBytes < limits.MinFreeDiskBytes)
            {
                return StatusCode(StatusCodes.Status507InsufficientStorage,
                    new { error = "insufficient_staging_storage" });
            }

            var stagingDirectory = Path.Combine(blobRoot, ".upload-staging", Guid.NewGuid().ToString("N"));
            Cairn.Server.Hosting.DataDirectory.CreatePrivate(Path.Combine(blobRoot, ".upload-staging"));
            Cairn.Server.Hosting.DataDirectory.CreatePrivate(stagingDirectory);
            try
            {
                var uploadPath = Path.Combine(stagingDirectory, "upload");
                long totalInputBytes = 0;
                var uploadOptions = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                    BufferSize = 81920, Options = FileOptions.Asynchronous
                };
                if (!OperatingSystem.IsWindows()) uploadOptions.UnixCreateMode = Cairn.Server.Hosting.DataDirectory.FileMode;
                await using (var upload = new FileStream(uploadPath, uploadOptions))
                {
                    var buffer = new byte[81920];
                    while (true)
                    {
                        var read = await Request.Body.ReadAsync(buffer, cancellationToken);
                        if (read == 0) break;
                        totalInputBytes += read;
                        if (totalInputBytes > limits.MaxInputBytes)
                            return StatusCode(StatusCodes.Status413PayloadTooLarge,
                                new { error = "upload_too_large" });
                        await upload.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    }
                    await upload.FlushAsync(cancellationToken);
                }
                if (totalInputBytes == 0)
                    return UnprocessableEntity(new { error = "upload_size" });

                var (assets, error) = await SitePackageReader.ReadAsync(Request.ContentType,
                    uploadPath, stagingDirectory, limits.ToPackageLimits(), cancellationToken);
                if (assets is null)
                {
                    if (error is "upload_too_large" or "expanded_entry_too_large" or "expanded_total_too_large")
                        return StatusCode(StatusCodes.Status413PayloadTooLarge, new { error });
                    return UnprocessableEntity(new { error });
                }

                var release = new SiteRelease
                {
                    SiteId = siteId, AuthorUserId = UserId, CreatedAt = clock.GetUtcNow()
                };
                var stored = new List<SiteAsset>();
                var committed = false;
                try
                {
                    foreach (var asset in assets)
                    {
                        var record = new SiteAsset
                        {
                            SiteReleaseId = release.Id, Path = asset.Path,
                            NormalizedPath = asset.Path.Normalize(System.Text.NormalizationForm.FormC).ToUpperInvariant(),
                            ContentType = asset.ContentType, Length = asset.Length, Sha256 = asset.Sha256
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
                        return NotFound();
                    var liveRole = await access.RecheckWriteRoleAsync(locked, UserId, cancellationToken);
                    if (liveRole < WorkspaceRole.ReadWrite) return Forbid();
                    db.SiteReleases.Add(release);
                    db.SiteAssets.AddRange(stored);
                    await db.SaveChangesAsync(cancellationToken);
                    var changed = await db.Sites
                        .Where(item => item.Id == siteId && item.CurrentReleaseId == site.CurrentReleaseId)
                        .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.CurrentReleaseId, release.Id),
                            cancellationToken);
                    if (changed != 1) return StatusCode(412, new { error = "revision_conflict" });
                    var quietPeriod = IndexChangePolicy.QuietPeriod(configuration);
                    await SiteIndexQueue.EnqueueAsync(db, siteId, release.Id, clock.GetUtcNow(),
                        quietPeriod, cancellationToken);
                    await Vault.ConsumerWork.Stamp(db, siteId, release.Id, null, cancellationToken);
                    await SearchDocs.UpsertSiteAsync(siteId, cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    committed = true;
                    wakeupBus?.WakeIfImmediate(IndexWakeupLane.SiteFast, quietPeriod);
                    Response.Headers.ETag = Tag(release.Id);
                    return StatusCode(StatusCodes.Status201Created, new { release.Id, fileCount = stored.Count });
                }
                finally
                {
                    if (!committed)
                        foreach (var asset in stored)
                            await blobs.DeleteAsync(asset.BlobKey, CancellationToken.None);
                }
            }
            finally
            {
                try
                {
                    if (Directory.Exists(stagingDirectory))
                        Directory.Delete(stagingDirectory, recursive: true);
                }
                catch (IOException) { }
            }
        }
        finally
        {
            stagingBudget.Release(reserve);
        }
    }

    [HttpPost("{releaseId:guid}/restore")]
    [Cairn.Server.Identity.BrowserAntiforgery]
    public async Task<IActionResult> Restore(Guid siteId, Guid releaseId, CancellationToken cancellationToken)
    {
        var (site, role) = await access.ResolveAsync(siteId, UserId, cancellationToken);
        if (site is null || role < WorkspaceRole.ReadOnly)
            return NotFound();
        if (role < WorkspaceRole.ReadWrite) return Forbid();
        if (site.CurrentReleaseId is null) return Conflict(new { error = "no_release" });
        if (string.IsNullOrEmpty(Request.Headers.IfMatch)) return StatusCode(428);
        if (Request.Headers.IfMatch.ToString() != Tag(site.CurrentReleaseId.Value)) return StatusCode(412);
        if (!await db.SiteReleases.AnyAsync(item => item.Id == releaseId && item.SiteId == siteId,
            cancellationToken)) return NotFound();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await SiteLexicalIndexWorker.LockSiteAsync(db, siteId, cancellationToken);
        var locked = await SitePublicLinkAccess.LockSiteAsync(db, siteId, cancellationToken);
        if (locked is null)
            return NotFound();
        var liveRole = await access.RecheckWriteRoleAsync(locked, UserId, cancellationToken);
        if (liveRole < WorkspaceRole.ReadWrite) return Forbid();
        var changed = await db.Sites
            .Where(item => item.Id == siteId && item.CurrentReleaseId == site.CurrentReleaseId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.CurrentReleaseId, releaseId), cancellationToken);
        if (changed != 1) return StatusCode(412);
        var quietPeriod = IndexChangePolicy.QuietPeriod(configuration);
        await SiteIndexQueue.EnqueueAsync(db, siteId, releaseId, clock.GetUtcNow(),
            quietPeriod, cancellationToken);
        await db.Set<Vault.ConsumerWork>().Where(w => w.ResourceId == siteId).ExecuteDeleteAsync(cancellationToken);
        await SearchDocs.UpsertSiteAsync(siteId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        wakeupBus?.WakeIfImmediate(IndexWakeupLane.SiteFast, quietPeriod);
        Response.Headers.ETag = Tag(releaseId);
        return NoContent();
    }

    private static string Tag(Guid id) => $"\"{id:N}\"";
}
