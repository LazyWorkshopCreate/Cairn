using System.Security.Claims;
using Cairn.Server.Data;
using Cairn.Server.Identity;
using Cairn.Server.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Files;

public sealed record RestoreRevisionRequest(string? Note);

public sealed record DuplicateRevisionRequest(string? Name, Guid? ParentId, string? Note);

public sealed record RevisionMetadataDto(
    Guid Id,
    int RevisionNumber,
    Guid? ParentRevisionId,
    Guid? RestoredFromRevisionId,
    int? RestoredFromRevisionNumber,
    Guid AuthorUserId,
    string AuthorDisplayName,
    string SourceKind,
    string? SourceClientId,
    string? Note,
    string ContentType,
    long Length,
    string Sha256,
    DateTimeOffset CreatedAt,
    bool IsCurrent);

[ApiController]
[Authorize]
[Route("v1/workspaces/{workspaceId:guid}/files/nodes/{nodeId:guid}")]
public sealed class FileRevisionsController(
    CairnDbContext db,
    WorkspaceAccessService access,
    FileTreeService tree,
    IImmutableBlobStore blobs,
    FileRevisionWriter revisionWriter,
    FileDiffService diffService,
    ILogger<FileRevisionsController> logger) : ControllerBase
{
    private Guid? CurrentUserId => Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    [HttpGet("revisions")]

    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> List(
        Guid workspaceId,
        Guid nodeId,
        [FromQuery] int limit = 30,
        [FromQuery] int? beforeRevisionNumber = null,
        CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 100)
            return BadRequest(new { error = "invalid_limit" });
        if (beforeRevisionNumber is <= 0)
            return BadRequest(new { error = "invalid_cursor" });

        var userId = CurrentUserId;
        if (userId is null) return Unauthorized();
        var (_, role) = await access.ResolveAsync(workspaceId, userId, cancellationToken);
        if (role < WorkspaceRole.ReadOnly) return NotFound();

        var node = await LoadActiveContentNodeAsync(workspaceId, nodeId, cancellationToken);
        if (node is null || node.CurrentRevisionId is null) return NotFound();

        var baseQuery = db.FileRevisions.AsNoTracking()
            .Where(item => item.FileNodeId == nodeId);
        var totalCount = await baseQuery.CountAsync(cancellationToken);
        var currentRevisionNumber = await baseQuery
            .Where(item => item.Id == node.CurrentRevisionId.Value)
            .Select(item => (int?)item.RevisionNumber)
            .SingleOrDefaultAsync(cancellationToken) ?? 0;

        var pageQuery = baseQuery;
        if (beforeRevisionNumber is int before)
            pageQuery = pageQuery.Where(item => item.RevisionNumber < before);

        var rows = await (
            from revision in pageQuery
            join user in db.Owners.AsNoTracking() on revision.AuthorUserId equals user.Id into users
            from author in users.DefaultIfEmpty()
            join restoredFrom in db.FileRevisions.AsNoTracking()
                on revision.RestoredFromRevisionId equals restoredFrom.Id into restoredTargets
            from restored in restoredTargets.DefaultIfEmpty()
            orderby revision.RevisionNumber descending
            select new RevisionMetadataDto(
                revision.Id,
                revision.RevisionNumber,
                revision.ParentRevisionId,
                revision.RestoredFromRevisionId,
                restored != null ? restored.RevisionNumber : null,
                revision.AuthorUserId,
                author != null ? author.DisplayName : "未知作者",
                revision.SourceKind,
                revision.SourceClientId,
                revision.Note,
                revision.ContentType,
                revision.Length,
                revision.Sha256,
                revision.CreatedAt,
                revision.Id == node.CurrentRevisionId.Value))
            .Take(limit + 1)
            .ToListAsync(cancellationToken);

        var hasMore = rows.Count > limit;
        var items = hasMore ? rows.Take(limit).ToList() : rows;
        int? nextCursor = hasMore && items.Count > 0 ? items[^1].RevisionNumber : null;

        Response.Headers.ETag = Tag(node.CurrentRevisionId.Value);
        Response.Headers.CacheControl = "no-store";
        Response.Headers.XContentTypeOptions = "nosniff";
        return Ok(new
        {
            nodeId = node.Id,
            name = node.Name,
            kind = node.Kind,
            currentRevisionId = node.CurrentRevisionId.Value,
            currentRevisionNumber,
            totalCount,
            hasMore,
            nextBeforeRevisionNumber = nextCursor,
            items
        });
    }

    [HttpGet("compare")]

    [EnableRateLimiting("compare")]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> Compare(
        Guid workspaceId,
        Guid nodeId,
        [FromQuery] Guid? baseRevisionId = null,
        [FromQuery] Guid? targetRevisionId = null,
        [FromQuery] string mode = "full",
        [FromQuery] int contextLines = 3,
        CancellationToken cancellationToken = default)
    {
        if (baseRevisionId is null || baseRevisionId == Guid.Empty)
            return BadRequest(new { error = "invalid_base_revision" });
        if (targetRevisionId == Guid.Empty)
            return BadRequest(new { error = "invalid_target_revision" });
        if (contextLines is < 0 or > 20)
            return BadRequest(new { error = "invalid_context_lines" });

        CompareRequestedMode? parsedMode = mode.ToLowerInvariant() switch
        {
            "full" => CompareRequestedMode.Full,
            "summary" => CompareRequestedMode.Summary,
            "patch" => CompareRequestedMode.Patch,
            "blocks" => CompareRequestedMode.Blocks,
            _ => null
        };
        if (parsedMode is null)
            return BadRequest(new { error = "invalid_mode" });

        var userId = CurrentUserId;
        if (userId is null) return Unauthorized();
        var (_, role) = await access.ResolveAsync(workspaceId, userId, cancellationToken);
        if (role < WorkspaceRole.ReadOnly) return NotFound();

        var node = await LoadActiveContentNodeAsync(workspaceId, nodeId, cancellationToken);
        if (node is null || node.CurrentRevisionId is null) return NotFound();

        var effectiveTargetId = targetRevisionId ?? node.CurrentRevisionId.Value;
        var revisionIds = baseRevisionId.Value == effectiveTargetId
            ? new[] { baseRevisionId.Value }
            : new[] { baseRevisionId.Value, effectiveTargetId };

        var rows = await (
            from revision in db.FileRevisions.AsNoTracking()
            where revision.FileNodeId == nodeId && revisionIds.Contains(revision.Id)
            join user in db.Owners.AsNoTracking() on revision.AuthorUserId equals user.Id into users
            from author in users.DefaultIfEmpty()
            select new
            {
                Revision = revision,
                AuthorDisplayName = author != null ? author.DisplayName : "未知作者"
            })
            .ToListAsync(cancellationToken);

        var baseRow = rows.FirstOrDefault(item => item.Revision.Id == baseRevisionId.Value);
        var targetRow = rows.FirstOrDefault(item => item.Revision.Id == effectiveTargetId);
        if (baseRow is null || targetRow is null) return NotFound();

        CompareResponseDto result;
        try
        {
            result = await diffService.CompareAsync(
                node,
                baseRow.Revision,
                baseRow.AuthorDisplayName,
                targetRow.Revision,
                targetRow.AuthorDisplayName,
                parsedMode.Value,
                contextLines,
                cancellationToken);
        }
        catch (FileNotFoundException)
        {
            return Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Stored revision is unavailable.");
        }

        Response.Headers.ETag = Tag(node.CurrentRevisionId.Value);
        Response.Headers.CacheControl = "no-store";
        Response.Headers.XContentTypeOptions = "nosniff";
        return Ok(result);
    }

    [HttpPost("revisions/{revisionId:guid}/restore")]
    [BrowserAntiforgery]
    public async Task<IActionResult> Restore(
        Guid workspaceId,
        Guid nodeId,
        Guid revisionId,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RestoreRevisionRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        var userId = CurrentUserId;
        if (userId is null) return Unauthorized();
        var (_, role) = await access.ResolveAsync(workspaceId, userId, cancellationToken);
        if (role < WorkspaceRole.ReadOnly) return NotFound();
        if (role < WorkspaceRole.ReadWrite) return Forbid();

        var note = FileRevisionWriter.NormalizeNote(request?.Note, out var noteTooLong);
        if (noteTooLong) return UnprocessableEntity(new { error = "note_too_long" });

        var node = await LoadActiveContentNodeAsync(workspaceId, nodeId, cancellationToken);
        if (node is null || node.CurrentRevisionId is null) return NotFound();

        var currentTag = Tag(node.CurrentRevisionId.Value);
        if (string.IsNullOrEmpty(Request.Headers.IfMatch))
            return StatusCode(StatusCodes.Status428PreconditionRequired);
        if (Request.Headers.IfMatch.ToString() != currentTag)
        {
            Response.Headers.ETag = currentTag;
            return StatusCode(StatusCodes.Status412PreconditionFailed,
                new { error = "revision_conflict", currentRevisionId = node.CurrentRevisionId });
        }

        var target = await db.FileRevisions.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == revisionId && item.FileNodeId == nodeId, cancellationToken);
        if (target is null) return NotFound();

        var current = await db.FileRevisions.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == node.CurrentRevisionId && item.FileNodeId == nodeId, cancellationToken);
        if (current is null) return NotFound();

        var (validationError, validated) = await ValidateStoredRevisionAsync(
            node.Name, target, cancellationToken);
        if (validationError is not null) return validationError;

        if (string.Equals(target.Sha256, current.Sha256, StringComparison.OrdinalIgnoreCase)
            && string.Equals(validated!.Value.ContentType, current.ContentType, StringComparison.Ordinal))
        {
            Response.Headers.ETag = currentTag;
            Response.Headers.CacheControl = "no-store";
            return Ok(new
            {
                restored = false,
                alreadyCurrent = true,
                nodeId = node.Id,
                revisionId = current.Id,
                revisionNumber = current.RevisionNumber
            });
        }

        var outcome = await revisionWriter.AdvanceExistingAsync(
            workspaceId,
            node,
            node.CurrentRevisionId.Value,
            validated!.Value.ContentType,

            target.Length,
            target.Sha256,
            userId.Value,
            User,
            async (blobKey, ct) =>
            {
                await using var source = blobs.OpenRead(target.BlobKey);
                await blobs.PutAsync(blobKey, source, ct);
            },
            cancellationToken,
            explicitSourceKind: "restore",
            restoredFromRevisionId: target.Id,
            note: note);

        switch (outcome.Status)
        {
            case AdvanceRevisionStatus.NodeNotFound:
                return NotFound();
            case AdvanceRevisionStatus.Conflict:
                if (outcome.CurrentRevisionId is Guid latestId)
                    Response.Headers.ETag = Tag(latestId);
                return StatusCode(StatusCodes.Status412PreconditionFailed,
                    new { error = "revision_conflict", currentRevisionId = outcome.CurrentRevisionId });
            case AdvanceRevisionStatus.TreeConflict:
                return Conflict(new { error = "tree_conflict" });
            case AdvanceRevisionStatus.Updated:
                var created = outcome.Revision!;
                logger.LogInformation(
                    "File revision restored for workspace {WorkspaceId} node {NodeId} from v{RestoredFromRevisionNumber} to v{NewRevisionNumber}",
                    workspaceId,
                    node.Id,
                    target.RevisionNumber,
                    created.RevisionNumber);
                Response.Headers.ETag = Tag(created.Id);
                Response.Headers.CacheControl = "no-store";
                return StatusCode(StatusCodes.Status201Created, new
                {
                    restored = true,
                    alreadyCurrent = false,
                    nodeId = node.Id,
                    revisionId = created.Id,
                    revisionNumber = created.RevisionNumber,
                    restoredFromRevisionId = target.Id,
                    restoredFromRevisionNumber = target.RevisionNumber
                });
            default:
                throw new InvalidOperationException($"Unexpected restore outcome: {outcome.Status}");
        }
    }

    [HttpPost("revisions/{revisionId:guid}/duplicate")]
    [BrowserAntiforgery]
    public async Task<IActionResult> Duplicate(
        Guid workspaceId,
        Guid nodeId,
        Guid revisionId,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] DuplicateRevisionRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        var userId = CurrentUserId;
        if (userId is null) return Unauthorized();
        var (_, role) = await access.ResolveAsync(workspaceId, userId, cancellationToken);
        if (role < WorkspaceRole.ReadOnly) return NotFound();
        if (role < WorkspaceRole.ReadWrite) return Forbid();

        var note = FileRevisionWriter.NormalizeNote(request?.Note, out var noteTooLong);
        if (noteTooLong) return UnprocessableEntity(new { error = "note_too_long" });

        var node = await LoadActiveContentNodeAsync(workspaceId, nodeId, cancellationToken);
        if (node is null || node.ParentId is null) return NotFound();

        var target = await db.FileRevisions.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == revisionId && item.FileNodeId == nodeId, cancellationToken);
        if (target is null) return NotFound();
        var destinationParentId = request?.ParentId ?? node.ParentId.Value;
        var parent = await db.FileNodes.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == destinationParentId
                && item.WorkspaceId == workspaceId
                && item.DeletedAt == null, cancellationToken);
        if (parent is null || !await tree.IsActiveNodeAsync(workspaceId, parent.Id, cancellationToken))
            return NotFound();
        if (parent.Kind is FileNodeKind.Image or FileNodeKind.Asset)
            return UnprocessableEntity(new { error = "invalid_parent" });

        var targetName = string.IsNullOrWhiteSpace(request?.Name)
            ? BuildDefaultDuplicateName(node.Name, target.RevisionNumber)
            : request.Name.Trim();
        if (!FilePath.ValidName(targetName) || FileContentValidator.HasUnsafeName(targetName))
            return UnprocessableEntity(new { error = "invalid_name" });

        if (!string.Equals(Path.GetExtension(node.Name), Path.GetExtension(targetName),
            StringComparison.OrdinalIgnoreCase))
            return UnprocessableEntity(new { error = "extension_conflict" });

        var (validationError, validated) = await ValidateStoredRevisionAsync(
            targetName, target, cancellationToken);
        if (validationError is not null) return validationError;

        var outcome = await revisionWriter.CreateNewNodeAsync(
            workspaceId,
            explicitNodeId: null,
            parentId: parent.Id,
            name: targetName,
            kind: node.Kind,
            contentType: validated!.Value.ContentType,

            length: target.Length,
            sha256: target.Sha256,
            actorUserId: userId.Value,
            actorPrincipal: User,
            writeBlobAsync: async (blobKey, ct) =>
            {
                await using var source = blobs.OpenRead(target.BlobKey);
                await blobs.PutAsync(blobKey, source, ct);
            },
            cancellationToken: cancellationToken,
            explicitSourceKind: "duplicate",
            restoredFromRevisionId: target.Id,
            note: note);

        switch (outcome.Status)
        {
            case CreateNodeStatus.ParentNotFound:
                return NotFound();
            case CreateNodeStatus.PathConflict:
                return Conflict(new { error = "path_conflict" });
            case CreateNodeStatus.TreeConflict:
                return Conflict(new { error = "tree_conflict" });
            case CreateNodeStatus.Created:
                var createdNode = outcome.Node!;
                var createdRev = outcome.Revision!;
                logger.LogInformation(
                    "File revision duplicated for workspace {WorkspaceId} sourceNode {SourceNodeId} targetNode {TargetNodeId} from v{RestoredFromRevisionNumber} to v{NewRevisionNumber}",
                    workspaceId,
                    node.Id,
                    createdNode.Id,
                    target.RevisionNumber,
                    createdRev.RevisionNumber);
                Response.Headers.ETag = Tag(createdRev.Id);
                Response.Headers.CacheControl = "no-store";
                return StatusCode(StatusCodes.Status201Created, new
                {
                    id = createdNode.Id,
                    parentId = createdNode.ParentId,
                    name = createdNode.Name,
                    kind = createdNode.Kind,
                    revisionId = createdRev.Id,
                    revisionNumber = createdRev.RevisionNumber,
                    restoredFromRevisionId = target.Id,
                    restoredFromRevisionNumber = target.RevisionNumber
                });
            default:
                throw new InvalidOperationException($"Unexpected duplicate outcome: {outcome.Status}");
        }
    }

    private async Task<FileNode?> LoadActiveContentNodeAsync(
        Guid workspaceId, Guid nodeId, CancellationToken cancellationToken)
    {
        var node = await db.FileNodes.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == nodeId
                && item.WorkspaceId == workspaceId
                && item.DeletedAt == null, cancellationToken);
        if (node is null || node.Kind == FileNodeKind.Folder
            || !await tree.IsActiveNodeAsync(workspaceId, node.Id, cancellationToken))
            return null;
        return node;
    }

    private async Task<(IActionResult? Error, ValidatedFile? Validated)> ValidateStoredRevisionAsync(
        string fileName, FileRevision revision, CancellationToken cancellationToken)
    {
        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        var head = new byte[64];
        var headLength = 0;
        var tail = new byte[2];
        var tailLength = 0;
        long actualLength = 0;

        try
        {
            await using var stream = blobs.OpenRead(revision.BlobKey);
            if (extension is ".md" or ".html")
            {
                if (revision.Length > FileContentValidator.TextLimit)
                    return (UnprocessableEntity(new { error = "unsupported_format" }), null);
                using var ms = new MemoryStream((int)Math.Min(revision.Length, FileContentValidator.TextLimit));
                await stream.CopyToAsync(ms, cancellationToken);
                var bytes = ms.ToArray();
                actualLength = bytes.Length;
                try
                {
                    FileContentValidator.StrictDecode(bytes);
                }
                catch (System.Text.DecoderFallbackException)
                {
                    return (UnprocessableEntity(new { error = "unsupported_format" }), null);
                }
                headLength = Math.Min(head.Length, bytes.Length);
                Array.Copy(bytes, 0, head, 0, headLength);
                tailLength = Math.Min(2, bytes.Length);
                if (tailLength > 0) Array.Copy(bytes, bytes.Length - tailLength, tail, 0, tailLength);
            }
            else
            {
                var buffer = new byte[81920];
                while (true)
                {
                    var read = await stream.ReadAsync(buffer, cancellationToken);
                    if (read == 0) break;
                    actualLength += read;
                    if (headLength < head.Length)
                    {
                        var take = Math.Min(read, head.Length - headLength);
                        buffer.AsSpan(0, take).CopyTo(head.AsSpan(headLength));
                        headLength += take;
                    }
                    if (read >= 2)
                    {
                        tail[0] = buffer[read - 2];
                        tail[1] = buffer[read - 1];
                        tailLength = 2;
                    }
                    else if (read == 1)
                    {
                        if (tailLength == 0)
                        {
                            tail[0] = buffer[0];
                            tailLength = 1;
                        }
                        else
                        {
                            tail[0] = tail[tailLength - 1];
                            tail[1] = buffer[0];
                            tailLength = 2;
                        }
                    }
                }

                if (extension == ".pptx")
                {
                    await using var pptxStream = blobs.OpenRead(revision.BlobKey);
                    if (!FileContentValidator.ValidatePptxContainer(pptxStream))
                        return (UnprocessableEntity(new { error = "invalid_pptx_package" }), null);
                }
            }
        }
        catch (FileNotFoundException)
        {
            return (Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Stored revision is unavailable."), null);
        }

        var validated = FileContentValidator.Validate(
            fileName,
            revision.ContentType,
            head.AsSpan(0, headLength),
            tail.AsSpan(0, tailLength),
            actualLength);
        if (validated is null || actualLength > validated.Value.MaxBytes)
            return (UnprocessableEntity(new { error = "unsupported_format" }), null);

        return (null, validated);
    }

    private static string BuildDefaultDuplicateName(string originalName, int revisionNumber)
    {
        var ext = Path.GetExtension(originalName);
        var stem = Path.GetFileNameWithoutExtension(originalName);
        var suffix = $" (v{revisionNumber} 副本){ext}";
        var maxStemLen = Math.Max(1, 200 - suffix.Length);
        if (stem.Length > maxStemLen) stem = stem[..maxStemLen];
        return stem + suffix;
    }

    private static string Tag(Guid revisionId) => $"\"{revisionId:N}\"";
}
