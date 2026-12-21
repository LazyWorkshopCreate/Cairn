using System.ComponentModel;
using System.IO.Compression;
using Cairn.Server.Data;
using Cairn.Server.Files;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Server;

namespace Cairn.Server.Mcp;

[McpServerToolType]
public sealed class RevisionTools(
    CairnDbContext db,
    FileTreeService tree,
    IImmutableBlobStore blobs,
    FileRevisionWriter revisionWriter,
    FileDiffService diffService,
    McpRequestContext ctx)
{
    private const int DefaultPageSize = 50;
    private const int MaxPageSize = 100;

    [McpServerTool(Name = "revision_list", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("List immutable revision history of a file node (newest first), with cursor pagination via 'beforeRevisionNumber'.")]
    public async Task<RevisionListDto> List(
        [Description("Workspace GUID.")] Guid workspaceId,
        [Description("File node GUID (specify 'nodeId' or 'path').")] Guid? nodeId = null,
        [Description("Workspace-relative file path (alternative to 'nodeId').")] string? path = null,
        [Description("Maximum items per page (1-100, default 50).")] int limit = DefaultPageSize,
        [Description("Return revisions with RevisionNumber strictly lower than this cursor.")] int? beforeRevisionNumber = null,
        CancellationToken cancellationToken = default)
    {
        var (_, _, node, resolvedPath) = await ctx.RequireActiveNodeAsync(
            workspaceId, nodeId, path, WorkspaceRole.ReadOnly, allowFolder: false, cancellationToken);

        var pageSize = Math.Clamp(limit, 1, MaxPageSize);
        var query = db.FileRevisions.AsNoTracking()
            .Where(item => item.FileNodeId == node.Id);
        if (beforeRevisionNumber is int before)
        {
            query = query.Where(item => item.RevisionNumber < before);
        }

        var rows = await query
            .OrderByDescending(item => item.RevisionNumber)
            .Take(pageSize + 1)
            .Select(item => new
            {
                item.Id,
                item.RevisionNumber,
                item.SourceKind,
                item.SourceClientId,
                item.Note,
                item.ParentRevisionId,
                item.RestoredFromRevisionId,
                item.ContentType,
                item.Length,
                item.Sha256,
                item.CreatedAt,
                item.AuthorUserId
            })
            .ToListAsync(cancellationToken);

        var hasMore = rows.Count > pageSize;
        var page = rows.Take(pageSize).ToList();
        var authorIds = page.Select(item => item.AuthorUserId).Distinct().ToList();
        var authorNames = authorIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Owners.AsNoTracking()
                .Where(item => authorIds.Contains(item.Id))
                .ToDictionaryAsync(item => item.Id, item => item.DisplayName, cancellationToken);

        var items = page
            .Select(item => new RevisionItemDto(
                item.Id,
                item.RevisionNumber,
                item.Id == node.CurrentRevisionId,
                item.SourceKind,
                item.SourceClientId,
                item.Note,
                item.ParentRevisionId,
                item.RestoredFromRevisionId,
                item.ContentType,
                item.Length,
                item.Sha256,
                item.CreatedAt,
                authorNames.GetValueOrDefault(item.AuthorUserId, string.Empty)))
            .ToList();

        var nextCursor = hasMore ? items[^1].RevisionNumber : (int?)null;
        return new RevisionListDto(workspaceId, node.Id, resolvedPath, node.CurrentRevisionId, items, hasMore, nextCursor);
    }

    [McpServerTool(Name = "revision_compare", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Compare two revisions of a file node using the server diff engine (modes: 'summary', 'patch', 'blocks', 'full').")]
    public async Task<CompareResponseDto> Compare(
        [Description("Workspace GUID.")] Guid workspaceId,
        [Description("File node GUID (specify 'nodeId' or 'path').")] Guid? nodeId = null,
        [Description("Workspace-relative file path (alternative to 'nodeId').")] string? path = null,
        [Description("Base revision GUID (defaults to target revision's parent).")] Guid? baseRevisionId = null,
        [Description("Target revision GUID (defaults to node's current revision).")] Guid? targetRevisionId = null,
        [Description("Diff mode: 'summary' | 'patch' | 'blocks' | 'full' (default 'summary').")] string mode = "summary",
        [Description("Context lines for unified diff (0-20, default 3).")] int contextLines = 3,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.TryParse<CompareRequestedMode>(mode.Trim(), ignoreCase: true, out var requestedMode))
        {
            throw McpToolException.Validation("Invalid diff 'mode'. Allowed values: 'full', 'summary', 'patch', 'blocks'.");
        }

        var (_, _, node, _) = await ctx.RequireActiveNodeAsync(
            workspaceId, nodeId, path, WorkspaceRole.ReadOnly, allowFolder: false, cancellationToken);

        var resolvedTargetId = targetRevisionId ?? node.CurrentRevisionId
            ?? throw McpToolException.NotFound("Node has no active revision to compare.");
        var targetRev = await db.FileRevisions.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == resolvedTargetId && item.FileNodeId == node.Id, cancellationToken)
            ?? throw McpToolException.NotFound("Target revision was not found on this file node.");

        var resolvedBaseId = baseRevisionId ?? targetRev.ParentRevisionId
            ?? throw McpToolException.Validation("Specify 'baseRevisionId' because target revision has no parent revision.");
        var baseRev = await db.FileRevisions.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == resolvedBaseId && item.FileNodeId == node.Id, cancellationToken)
            ?? throw McpToolException.NotFound("Base revision was not found on this file node.");

        var authorIds = new[] { baseRev.AuthorUserId, targetRev.AuthorUserId }.Distinct().ToList();
        var authors = await db.Owners.AsNoTracking()
            .Where(item => authorIds.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, item => item.DisplayName, cancellationToken);

        return await diffService.CompareAsync(
            node,
            baseRev,
            authors.GetValueOrDefault(baseRev.AuthorUserId, string.Empty),
            targetRev,
            authors.GetValueOrDefault(targetRev.AuthorUserId, string.Empty),
            requestedMode,
            Math.Clamp(contextLines, 0, 20),
            cancellationToken);
    }

    [McpServerTool(Name = "revision_restore", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("Restore an earlier historical revision as a new current revision on the same file node using CAS 'ifMatch'.")]
    public async Task<RevisionRestoreResultDto> Restore(
        [Description("Workspace GUID.")] Guid workspaceId,
        [Description("Historical revision GUID to restore from.")] Guid targetRevisionId,
        [Description("Current 'revisionId' from 'file_get' for CAS concurrency check.")] string ifMatch,
        [Description("File node GUID (specify 'nodeId' or 'path').")] Guid? nodeId = null,
        [Description("Workspace-relative file path (alternative to 'nodeId').")] string? path = null,
        [Description("Optional revision note (max 200 chars).")] string? note = null,
        CancellationToken cancellationToken = default)
    {
        var cleanNote = FileRevisionWriter.NormalizeNote(note, out var noteTooLong);
        if (noteTooLong)
        {
            throw McpToolException.Validation($"Revision 'note' cannot exceed {FileRevisionWriter.MaxNoteLength} characters.");
        }

        var (_, _, node, resolvedPath) = await ctx.RequireActiveNodeAsync(
            workspaceId, nodeId, path, WorkspaceRole.ReadWrite, allowFolder: false, cancellationToken);

        var expectedRev = McpRequestContext.ParseRevisionMatch(
            ifMatch, node.CurrentRevisionId, "Call 'file_get' to obtain the current 'revisionId' before restoring.");

        var currentRev = node.CurrentRevisionId is null
            ? null
            : await db.FileRevisions.AsNoTracking()
                .SingleOrDefaultAsync(item => item.Id == node.CurrentRevisionId && item.FileNodeId == node.Id, cancellationToken);
        if (currentRev is null)
        {
            throw McpToolException.NotFound("Current revision does not exist.");
        }

        var targetRev = await db.FileRevisions.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == targetRevisionId && item.FileNodeId == node.Id, cancellationToken)
            ?? throw McpToolException.NotFound("Target historical revision was not found on this file node.");

        var validated = await ValidateStoredRevisionAsync(node.Name, targetRev, cancellationToken);
        if (string.Equals(targetRev.Sha256, currentRev.Sha256, StringComparison.OrdinalIgnoreCase)
            && string.Equals(validated.ContentType, currentRev.ContentType, StringComparison.Ordinal))
        {
            return new RevisionRestoreResultDto(
                workspaceId,
                node.Id,
                resolvedPath,
                currentRev.Id,
                currentRev.RevisionNumber,
                targetRev.Id,
                currentRev.SourceKind,
                AlreadyCurrent: true);
        }

        var outcome = await revisionWriter.AdvanceExistingAsync(
            workspaceId,
            node,
            expectedRev,
            validated.ContentType,

            targetRev.Length,
            targetRev.Sha256,
            ctx.RequireAuthorizationSubject(),
            ctx.User,
            async (blobKey, ct) =>
            {
                await using var source = blobs.OpenRead(targetRev.BlobKey);
                await blobs.PutAsync(blobKey, source, ct);
            },
            cancellationToken,
            explicitSourceKind: "restore",
            restoredFromRevisionId: targetRev.Id,
            note: cleanNote);

        return outcome.Status switch
        {
            AdvanceRevisionStatus.NodeNotFound => throw McpToolException.NotFound("Node was deleted or moved."),
            AdvanceRevisionStatus.Conflict => throw McpToolException.RevisionConflict(
                "Document changed concurrently during restore.", currentRevisionId: outcome.CurrentRevisionId),
            AdvanceRevisionStatus.TreeConflict => throw McpToolException.Conflict("tree_conflict", "Concurrent tree modification conflict; retry."),
            AdvanceRevisionStatus.Updated => new RevisionRestoreResultDto(
                workspaceId,
                node.Id,
                resolvedPath,
                outcome.Revision!.Id,
                outcome.Revision.RevisionNumber,
                targetRev.Id,
                outcome.Revision.SourceKind,
                AlreadyCurrent: false),
            _ => throw new InvalidOperationException($"Unexpected advance outcome: {outcome.Status}")
        };
    }

    [McpServerTool(Name = "revision_duplicate", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Duplicate any revision of a file node into a new file in the same workspace.")]
    public async Task<RevisionDuplicateResultDto> Duplicate(
        [Description("Workspace GUID.")] Guid workspaceId,
        [Description("Source revision GUID to copy from.")] Guid targetRevisionId,
        [Description("Source file node GUID (specify 'nodeId' or 'path').")] Guid? nodeId = null,
        [Description("Source workspace-relative file path (alternative to 'nodeId').")] string? path = null,
        [Description("Optional new file name (must preserve extension). Defaults to '<stem> (vN 副本)<ext>'.")] string? newName = null,
        [Description("Optional destination folder GUID (defaults to source file's folder).")] Guid? destinationFolderId = null,
        [Description("Optional destination folder path (alternative to 'destinationFolderId').")] string? destinationFolderPath = null,
        [Description("Optional revision note (max 200 chars).")] string? note = null,
        CancellationToken cancellationToken = default)
    {
        var cleanNote = FileRevisionWriter.NormalizeNote(note, out var noteTooLong);
        if (noteTooLong)
        {
            throw McpToolException.Validation($"Revision 'note' cannot exceed {FileRevisionWriter.MaxNoteLength} characters.");
        }

        var (_, _, node, _) = await ctx.RequireActiveNodeAsync(
            workspaceId, nodeId, path, WorkspaceRole.ReadWrite, allowFolder: false, cancellationToken);

        var targetRev = await db.FileRevisions.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == targetRevisionId && item.FileNodeId == node.Id, cancellationToken)
            ?? throw McpToolException.NotFound("Target revision was not found on this file node.");

        var destParentId = await ResolveDestinationFolderAsync(
            workspaceId, node.ParentId!.Value, destinationFolderId, destinationFolderPath, cancellationToken);

        var targetName = BuildDuplicateName(node.Name, targetRev.RevisionNumber, newName);
        var validated = await ValidateStoredRevisionAsync(targetName, targetRev, cancellationToken);

        var outcome = await revisionWriter.CreateNewNodeAsync(
            workspaceId,
            null,
            destParentId,
            targetName,
            node.Kind,
            validated.ContentType,

            targetRev.Length,
            targetRev.Sha256,
            ctx.RequireAuthorizationSubject(),
            ctx.User,
            async (blobKey, ct) =>
            {
                await using var source = blobs.OpenRead(targetRev.BlobKey);
                await blobs.PutAsync(blobKey, source, ct);
            },
            cancellationToken,
            explicitSourceKind: "duplicate",
            restoredFromRevisionId: targetRev.Id,
            note: cleanNote);

        return outcome.Status switch
        {
            CreateNodeStatus.ParentNotFound => throw McpToolException.NotFound("Destination folder no longer exists."),
            CreateNodeStatus.PathConflict => throw McpToolException.Conflict("path_conflict", $"A file named '{targetName}' already exists in the destination folder."),
            CreateNodeStatus.TreeConflict => throw McpToolException.Conflict("tree_conflict", "Concurrent tree modification conflict; retry."),
            CreateNodeStatus.Created => new RevisionDuplicateResultDto(
                workspaceId,
                outcome.Node!.Id,
                destParentId,
                targetName,
                outcome.Revision!.Id,
                outcome.Revision.RevisionNumber,
                targetRev.Id,
                outcome.Revision.SourceKind),
            _ => throw new InvalidOperationException($"Unexpected create outcome: {outcome.Status}")
        };
    }

    private async Task<Guid> ResolveDestinationFolderAsync(
        Guid workspaceId,
        Guid defaultParentId,
        Guid? destinationFolderId,
        string? destinationFolderPath,
        CancellationToken cancellationToken)
    {
        if (destinationFolderId is null && string.IsNullOrWhiteSpace(destinationFolderPath))
        {
            return defaultParentId;
        }

        if (!string.IsNullOrWhiteSpace(destinationFolderPath))
        {
            var clean = McpRequestContext.NormalizeOptionalPath(destinationFolderPath);
            if (string.IsNullOrEmpty(clean))
            {
                var root = await tree.EnsureRootAsync(workspaceId, cancellationToken);
                return root.Id;
            }
            var segments = FilePath.Parse(clean)
                ?? throw McpToolException.Validation("Invalid 'destinationFolderPath'.");
            var resolved = await tree.ResolveAsync(workspaceId, segments, cancellationToken);
            if (resolved is null || resolved.Kind is not (FileNodeKind.Folder or FileNodeKind.Markdown or FileNodeKind.Html) || resolved.DeletedAt is not null)
            {
                throw McpToolException.NotFound("Destination folder or parent document was not found.");
            }
            return resolved.Id;
        }

        var folder = await db.FileNodes.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == destinationFolderId!.Value
                && item.WorkspaceId == workspaceId
                && (item.Kind == FileNodeKind.Folder || item.Kind == FileNodeKind.Markdown || item.Kind == FileNodeKind.Html)
                && item.DeletedAt == null, cancellationToken);
        if (folder is null || !await tree.IsActiveNodeAsync(workspaceId, folder.Id, cancellationToken))
        {
            throw McpToolException.NotFound("Destination folder was not found.");
        }
        return folder.Id;
    }

    private static string BuildDuplicateName(string sourceName, int revNumber, string? requestedName)
    {
        var ext = Path.GetExtension(sourceName);
        if (string.IsNullOrWhiteSpace(requestedName))
        {
            var stem = Path.GetFileNameWithoutExtension(sourceName);
            var suffix = $" (v{revNumber} 副本){ext}";
            var maxStemLen = Math.Max(1, 200 - suffix.Length);
            var boundedStem = stem.Length <= maxStemLen ? stem : stem[..maxStemLen];
            return boundedStem + suffix;
        }

        var trimmed = requestedName.Trim();
        if (!FilePath.ValidName(trimmed) || FileContentValidator.HasUnsafeName(trimmed))
        {
            throw McpToolException.Validation("Invalid duplicate file name.");
        }
        if (!string.Equals(Path.GetExtension(trimmed), ext, StringComparison.OrdinalIgnoreCase))
        {
            throw McpToolException.Validation($"Duplicate file name must preserve the '{ext}' extension.");
        }
        return trimmed;
    }

    private async Task<ValidatedFile> ValidateStoredRevisionAsync(
        string fileName,
        FileRevision revision,
        CancellationToken cancellationToken)
    {
        var bytes = await blobs.ReadAsync(revision.BlobKey, cancellationToken);
        var validated = FileContentValidator.Validate(fileName, revision.ContentType, bytes)
            ?? throw McpToolException.UnsupportedFormat("unsupported_format", "Stored revision content failed validation.");

        if (string.Equals(validated.Extension, ".pptx", StringComparison.OrdinalIgnoreCase))
        {
            await using var ms = new MemoryStream(bytes, writable: false);
            try
            {
                if (!FileContentValidator.ValidatePptxContainer(ms))
                {
                    throw McpToolException.UnsupportedFormat("invalid_pptx_package", "Stored PPTX revision failed security container checks.");
                }
            }
            catch (InvalidDataException)
            {
                throw McpToolException.UnsupportedFormat("invalid_pptx_package", "Stored PPTX archive is corrupted.");
            }
        }

        return validated;
    }

    public sealed record RevisionItemDto(
        Guid RevisionId,
        int RevisionNumber,
        bool IsCurrent,
        string SourceKind,
        string? SourceClientId,
        string? Note,
        Guid? ParentRevisionId,
        Guid? RestoredFromRevisionId,
        string ContentType,
        long Length,
        string Sha256,
        DateTimeOffset CreatedAt,
        string AuthorDisplayName);

    public sealed record RevisionListDto(
        Guid WorkspaceId,
        Guid NodeId,
        string Path,
        Guid? CurrentRevisionId,
        IReadOnlyList<RevisionItemDto> Items,
        bool HasMore,
        int? NextBeforeRevisionNumber);

    public sealed record RevisionRestoreResultDto(
        Guid WorkspaceId,
        Guid NodeId,
        string Path,
        Guid RevisionId,
        int RevisionNumber,
        Guid RestoredFromRevisionId,
        string SourceKind,
        bool AlreadyCurrent);

    public sealed record RevisionDuplicateResultDto(
        Guid WorkspaceId,
        Guid NewNodeId,
        Guid ParentFolderId,
        string Name,
        Guid RevisionId,
        int RevisionNumber,
        Guid CopiedFromRevisionId,
        string SourceKind);
}
