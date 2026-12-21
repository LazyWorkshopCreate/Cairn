using System.ComponentModel;
using System.Text.Json;
using Cairn.Server.Indexing;
using Cairn.Server.Data;
using Cairn.Server.Files;
using Cairn.Server.Projects;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Server;
using Npgsql;

namespace Cairn.Server.Mcp;

[McpServerToolType]
public sealed class TreeTools(
    CairnDbContext db,
    FileTreeService tree,
    TimeProvider clock,
    McpRequestContext ctx,
    SearchDocumentWriter? searchDocs = null)
{
    private SearchDocumentWriter SearchDocs => searchDocs ?? new SearchDocumentWriter(db, CjkBigramSearchTokenizer.Default);
    [McpServerTool(Name = "tree_get", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Browse a workspace folder up to specified depth (1-5). Returns node IDs, paths, treeVersion tags ('vN'), and currentRevisionId values." + CairnAccessPolicy.ReadHint)]
    public async Task<TreeGetDto> GetTree(
        [Description("Workspace GUID.")] Guid workspaceId,
        [Description("Optional relative folder path (omit for workspace root).")] string? path = null,
        [Description("Traversal depth (1 to 5, default 3).")] int depth = 3,
        CancellationToken cancellationToken = default)
    {
        if (depth is < 1 or > 5)
        {
            throw McpToolException.Validation("'depth' must be between 1 and 5.");
        }

        await ctx.RequireEffectiveWorkspaceAccessAsync(workspaceId, WorkspaceRole.ReadOnly, cancellationToken);
        var root = await db.FileNodes.AsNoTracking()
            .SingleOrDefaultAsync(item => item.WorkspaceId == workspaceId && item.ParentId == null, cancellationToken)
            ?? await tree.EnsureRootAsync(workspaceId, cancellationToken);

        var cleanPath = McpRequestContext.NormalizeOptionalPath(path);
        var startNode = root;
        if (cleanPath is not null)
        {
            var segments = FilePath.Parse(cleanPath)
                ?? throw McpToolException.Validation("Invalid folder path.");
            startNode = await tree.ResolveAsync(workspaceId, segments, cancellationToken)
                ?? throw McpToolException.NotFound("Folder path not found in workspace.");
            if (startNode.Kind is not (FileNodeKind.Folder or FileNodeKind.Markdown or FileNodeKind.Html))
            {
                throw McpToolException.Validation("Target path refers to a media or binary asset, not a folder or document.", "Pass a folder or document path or use 'file_get'.");
            }
        }

        var rows = await (
            from node in db.FileNodes.AsNoTracking()
            join rev in db.FileRevisions.AsNoTracking()
                on node.CurrentRevisionId equals rev.Id into revs
            from rev in revs.DefaultIfEmpty()
            where node.WorkspaceId == workspaceId && node.DeletedAt == null && node.ParentId != null
            orderby node.SortOrder, node.Name
            select new NodeTreeRow(
                node.Id,
                node.ParentId!.Value,
                node.Name,
                node.Kind,
                node.Description,
                node.Tags,
                node.TreeVersion,
                node.CurrentRevisionId,
                rev != null ? (int?)rev.RevisionNumber : null,
                rev != null ? (long?)rev.Length : null,
                rev != null ? rev.CreatedAt : node.CreatedAt)).ToListAsync(cancellationToken);

        var byParent = rows.ToLookup(item => item.ParentId);
        var entries = new List<TreeNodeDto>();

        void Traverse(Guid parentId, string prefix, int remainingDepth)
        {
            if (remainingDepth <= 0)
            {
                return;
            }

            foreach (var child in byParent[parentId])
            {
                var nodePath = string.IsNullOrEmpty(prefix) ? child.Name : $"{prefix}/{child.Name}";
                var hasChildren = byParent[child.Id].Any();
                entries.Add(new TreeNodeDto(
                    child.Id,
                    child.ParentId,
                    child.Name,
                    nodePath,
                    child.Kind.ToString().ToLowerInvariant(),
                    child.Description,
                    child.Tags,
                    child.TreeVersion,
                    $"v{child.TreeVersion}",
                    child.CurrentRevisionId,
                    child.RevisionNumber,
                    child.Length,
                    child.UpdatedAt,
                    hasChildren));

                if (child.Kind is not (FileNodeKind.Image or FileNodeKind.Asset) && remainingDepth > 1)
                {
                    Traverse(child.Id, nodePath, remainingDepth - 1);
                }
            }
        }

        Traverse(startNode.Id, cleanPath ?? string.Empty, depth);
        ctx.RecordAuditResult("folder", startNode.Id, workspaceId, entries.Count);
        return new TreeGetDto(workspaceId, startNode.Id, cleanPath ?? string.Empty, depth, entries);
    }

    [McpServerTool(Name = "folder_create", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Create a folder (and missing ancestor folders) at the given workspace-relative path. Idempotent when folder already exists.")]
    public async Task<FolderCreatedDto> CreateFolder(
        [Description("Workspace GUID.")] Guid workspaceId,
        [Description("Relative folder path (e.g. 'docs/architecture').")] string path,
        CancellationToken cancellationToken)
    {
        await ctx.RequireEffectiveWorkspaceAccessAsync(workspaceId, WorkspaceRole.ReadWrite, cancellationToken);
        var cleanPath = McpRequestContext.NormalizeOptionalPath(path);
        var segments = FilePath.Parse(cleanPath)
            ?? throw McpToolException.Validation("Invalid folder path.");

        try
        {
            return await SerializableRetry.ExecuteAsync(db, async (transaction, ct) =>
            {
                await FileSearchChunkMaintenance.LockWorkspaceAsync(db, workspaceId, ct);
                var folder = await ApplyAsync(ct);
                await transaction.CommitAsync(ct);
                return folder;
            }, cancellationToken);
        }
        catch (Exception ex) when (SerializableRetry.IsSerializationFailure(ex))
        {
            throw McpToolException.Conflict("tree_conflict", "Concurrent tree modification conflict; retry.");
        }

        async Task<FolderCreatedDto> ApplyAsync(CancellationToken ct)
        {
            var current = await tree.EnsureRootAsync(workspaceId, ct);
            var anyCreated = false;

            foreach (var segment in segments)
            {
                var normalized = FilePath.Normalize(segment);
                var existing = await db.FileNodes.AsNoTracking()
                    .SingleOrDefaultAsync(item => item.WorkspaceId == workspaceId
                        && item.ParentId == current.Id
                        && item.NormalizedName == normalized
                        && item.DeletedAt == null, ct);

                if (existing is not null)
                {
                    if (existing.Kind is not (FileNodeKind.Folder or FileNodeKind.Markdown or FileNodeKind.Html))
                    {
                        throw McpToolException.Conflict("path_conflict", $"A media or binary asset already occupies '{segment}'.");
                    }
                    current = existing;
                    continue;
                }

                var sortOrder = (await db.FileNodes
                    .Where(item => item.ParentId == current.Id && item.DeletedAt == null)
                    .Select(item => (long?)item.SortOrder)
                    .MaxAsync(ct) ?? 0) + 1024;
                var folder = new FileNode
                {
                    Id = Guid.NewGuid(),
                    WorkspaceId = workspaceId,
                    ParentId = current.Id,
                    Name = segment,
                    NormalizedName = normalized,
                    Kind = FileNodeKind.Folder,
                    CreatedAt = clock.GetUtcNow(),
                    SortOrder = sortOrder
                };
                db.FileNodes.Add(folder);
                try
                {
                    await db.SaveChangesAsync(ct);
                }
                catch (DbUpdateException ex) when (IsUniqueConflict(ex))
                {
                    throw McpToolException.Conflict("path_conflict", $"Folder '{segment}' already exists concurrently.");
                }

                current = folder;
                anyCreated = true;
            }

            return new FolderCreatedDto(
                workspaceId,
                current.Id,
                string.Join('/', segments),
                current.ParentId!.Value,
                current.TreeVersion,
                $"v{current.TreeVersion}",
                anyCreated);
        }
    }

    [McpServerTool(Name = "node_update_metadata", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Update description and tags of a file or folder node using its 'treeVersion' CAS token ('ifMatch').")]
    public async Task<NodeMetadataUpdatedDto> UpdateMetadata(
        [Description("Workspace GUID.")] Guid workspaceId,
        [Description("Node GUID.")] Guid nodeId,
        [Description("Current treeVersion tag (e.g. 'v0') or number from 'tree_get'.")] string ifMatch,
        [Description("Updated description.")] string? description = null,
        [Description("Updated tags.")] string[]? tags = null,
        CancellationToken cancellationToken = default)
    {
        var (_, _, node, _) = await ctx.RequireActiveNodeAsync(workspaceId, nodeId, null, WorkspaceRole.ReadWrite, allowFolder: true, cancellationToken);
        var metadata = HumanMetadata.Validate(description ?? node.Description, tags ?? node.Tags)
            ?? throw McpToolException.Validation("Invalid description or tags.");
        var expectedVersion = McpRequestContext.ParseVersionMatch(ifMatch, 'v', node.TreeVersion, "node");

        var changed = await SearchDocumentWriter.ExecuteAtomicAsync(db, async ct =>
        {
            await FileSearchChunkMaintenance.LockWorkspaceAsync(db, workspaceId, ct);
            var updated = await db.FileNodes
                .Where(item => item.Id == nodeId && item.WorkspaceId == workspaceId
                    && item.TreeVersion == expectedVersion && item.DeletedAt == null)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.Description, metadata.Description)
                    .SetProperty(item => item.Tags, metadata.Tags)
                    .SetProperty(item => item.TreeVersion, item => item.TreeVersion + 1), ct);
            if (updated == 1 && node.Kind != FileNodeKind.Folder)
                await SearchDocs.UpsertFileNodeAsync(nodeId, ct);
            return updated;
        }, cancellationToken);
        if (changed != 1)
        {
            var latest = await db.FileNodes.AsNoTracking()
                .Where(item => item.Id == nodeId)
                .Select(item => (long?)item.TreeVersion)
                .SingleOrDefaultAsync(cancellationToken);
            throw McpToolException.RevisionConflict("Node metadata/treeVersion changed concurrently.", currentVersion: latest);
        }

        var nextVersion = expectedVersion + 1;
        return new NodeMetadataUpdatedDto(nodeId, metadata.Description, metadata.Tags, nextVersion, $"v{nextVersion}");
    }

    [McpServerTool(Name = "node_move_or_rename", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Rename, move to another folder, or reorder a file/folder node using its 'treeVersion' ('ifMatch').")]
    public async Task<NodeMovedDto> MoveOrRename(
        [Description("Workspace GUID.")] Guid workspaceId,
        [Description("Node GUID to move or rename.")] Guid nodeId,
        [Description("Current treeVersion tag (e.g. 'v0') or number.")] string ifMatch,
        [Description("Optional new name (must keep compatible file kind/extension).")] string? newName = null,
        [Description("Optional destination parent folder GUID (defaults to current parent).")] Guid? newParentId = null,
        [Description("Optional sibling node GUID before which this node will be ordered.")] Guid? positionBeforeNodeId = null,
        CancellationToken cancellationToken = default)
    {
        await ctx.RequireEffectiveWorkspaceAccessAsync(workspaceId, WorkspaceRole.ReadWrite, cancellationToken);
        return await MoveAsync(null, null);

        async Task<NodeMovedDto> MoveAsync(Func<CancellationToken, Task>? guard,
            Func<NodeMovedDto, CancellationToken, Task>? record)
        {
            try
            {
                return await SerializableRetry.ExecuteAsync(db, async (transaction, ct) =>
                {
                    await FileSearchChunkMaintenance.LockWorkspaceAsync(db, workspaceId, ct);
                    if (guard is not null)
                    {
                        await guard(ct);
                        await ctx.RequireEffectiveWorkspaceAccessAsync(workspaceId, WorkspaceRole.ReadWrite, ct);
                    }
                    var node = await db.FileNodes
                        .SingleOrDefaultAsync(item => item.Id == nodeId && item.WorkspaceId == workspaceId && item.DeletedAt == null, ct);
                    if (node is null || node.ParentId is null || !await tree.IsActiveNodeAsync(workspaceId, node.Id, ct))
                    {
                        throw McpToolException.NotFound("Node not found in workspace.");
                    }

                    var expectedVersion = McpRequestContext.ParseVersionMatch(ifMatch, 'v', node.TreeVersion, "node");
                    var targetName = string.IsNullOrWhiteSpace(newName) ? node.Name : newName.Trim();
                    if (!FilePath.ValidName(targetName))
                    {
                        throw McpToolException.Validation("Invalid node name.");
                    }
                    if (!ValidNameForKind(targetName, node.Kind))
                    {
                        throw McpToolException.Validation("New file name extension is incompatible with node kind.", errorCode: "type_conflict");
                    }
                    if (node.Kind == FileNodeKind.Asset
                        && !string.Equals(Path.GetExtension(node.Name), Path.GetExtension(targetName), StringComparison.OrdinalIgnoreCase))
                    {
                        throw McpToolException.Validation("Changing extension of an asset node is not allowed.", errorCode: "extension_conflict");
                    }

                    var targetParentId = newParentId ?? node.ParentId.Value;
                    var parent = await db.FileNodes.AsNoTracking()
                        .SingleOrDefaultAsync(item => item.Id == targetParentId
                            && item.WorkspaceId == workspaceId
                            && item.Kind != FileNodeKind.Image && item.Kind != FileNodeKind.Asset
                            && item.DeletedAt == null, ct)
                        ?? throw McpToolException.NotFound("Destination parent folder not found.");

                    var placementError = await tree.PlacementErrorAsync(workspaceId, parent.Id, node.Id, ct);
                    if (placementError is not null)
                        throw placementError == "not_found" ? McpToolException.NotFound("Destination folder is unavailable.")
                            : McpToolException.Validation("The requested move would create a cycle or exceed tree depth.", errorCode: placementError);

                    var movedOrRenamed = node.Name != targetName || node.ParentId != targetParentId;
                    var normalizedTargetName = FilePath.Normalize(targetName);
                    if (movedOrRenamed && await db.FileNodes.AnyAsync(item =>
                            item.ParentId == targetParentId
                            && item.WorkspaceId == workspaceId
                            && item.NormalizedName == normalizedTargetName
                            && item.DeletedAt == null
                            && item.Id != node.Id, ct))
                    {
                        throw McpToolException.Conflict("path_conflict", $"Another node named '{targetName}' already exists in target folder.");
                    }

                    var originalParentId = node.ParentId.Value;
                    if (positionBeforeNodeId is not null || targetParentId != originalParentId)
                    {
                        var destination = await db.FileNodes
                            .Where(item => item.ParentId == targetParentId && item.WorkspaceId == workspaceId && item.DeletedAt == null)
                            .OrderBy(item => item.SortOrder).ThenBy(item => item.Name)
                            .ToListAsync(ct);
                        destination.RemoveAll(item => item.Id == node.Id);
                        var index = positionBeforeNodeId is null
                            ? destination.Count
                            : destination.FindIndex(item => item.Id == positionBeforeNodeId.Value);
                        if (index < 0)
                        {
                            throw McpToolException.Validation("'positionBeforeNodeId' does not exist in target folder.", errorCode: "invalid_position");
                        }
                        destination.Insert(index, node);
                        for (var i = 0; i < destination.Count; i++)
                        {
                            destination[i].SortOrder = (i + 1L) * 1024;
                        }
                        if (targetParentId != originalParentId)
                        {
                            var sourceSiblings = await db.FileNodes
                                .Where(item => item.ParentId == originalParentId && item.WorkspaceId == workspaceId
                                    && item.DeletedAt == null && item.Id != node.Id)
                                .OrderBy(item => item.SortOrder).ThenBy(item => item.Name)
                                .ToListAsync(ct);
                            for (var i = 0; i < sourceSiblings.Count; i++)
                            {
                                sourceSiblings[i].SortOrder = (i + 1L) * 1024;
                            }
                        }
                    }

                    node.ParentId = targetParentId;
                    node.Name = targetName;
                    node.NormalizedName = normalizedTargetName;
                    node.TreeVersion = expectedVersion + 1;

                    try { await db.SaveChangesAsync(ct); }
                    catch (DbUpdateException ex) when (IsUniqueConflict(ex))
                    {
                        throw McpToolException.Conflict("path_conflict", $"Target path '{targetName}' conflicts with an existing node.");
                    }
                    catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
                    {
                        throw McpToolException.Conflict("tree_conflict", "Concurrent tree modification conflict.");
                    }

                    var newPath = await ctx.ResolveActivePathAsync(workspaceId, node, ct);
                    if (movedOrRenamed)
                        await SearchDocs.RefreshFileSubtreePathsAsync(node.Id, ct);
                    var result = new NodeMovedDto(
                        node.Id,
                        targetParentId,
                        targetName,
                        newPath,
                        node.TreeVersion,
                        $"v{node.TreeVersion}",
                        movedOrRenamed);
                    if (record is not null) await record(result, ct);
                    await SerializableRetry.CommitAsync(transaction, ct);
                    return result;
                }, cancellationToken);
            }
            catch (Exception ex) when (SerializableRetry.IsSerializationFailure(ex))
            {
                throw McpToolException.Conflict("tree_conflict", "Concurrent tree modification conflict; retry.");
            }
        }
    }

    [McpServerTool(Name = "node_delete", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("Soft-delete a file or folder (and all descendants) using CAS 'ifMatch' treeVersion (and optional 'expectedRevisionId' guard).")]
    public async Task<NodeDeletedDto> DeleteNode(
        [Description("Workspace GUID.")] Guid workspaceId,
        [Description("Node GUID to delete.")] Guid nodeId,
        [Description("Current treeVersion tag (e.g. 'v0') or number from 'tree_get'.")] string ifMatch,
        [Description("Optional currentRevisionId guard to abort deletion if file content changed remotely.")] string? expectedRevisionId = null,
        CancellationToken cancellationToken = default)
    {
        await ctx.RequireEffectiveWorkspaceAccessAsync(workspaceId, WorkspaceRole.ReadWrite, cancellationToken);

        Guid? parsedExpectedRevision = null;
        if (!string.IsNullOrWhiteSpace(expectedRevisionId))
        {
            var trimmed = McpRequestContext.TrimQuotes(expectedRevisionId);
            if (!Guid.TryParse(trimmed, out var revGuid))
            {
                throw McpToolException.Validation("Invalid 'expectedRevisionId' GUID format.");
            }
            parsedExpectedRevision = revGuid;
        }

        try
        {
            return await SerializableRetry.ExecuteAsync(db, async (transaction, ct) =>
            {
                await FileSearchChunkMaintenance.LockWorkspaceAsync(db, workspaceId, ct);
                var node = await db.FileNodes.AsNoTracking()
                    .SingleOrDefaultAsync(item => item.Id == nodeId && item.WorkspaceId == workspaceId && item.DeletedAt == null, ct);
                if (node is null || node.ParentId is null || !await tree.IsActiveNodeAsync(workspaceId, node.Id, ct))
                {
                    throw McpToolException.NotFound("Node not found or already deleted.");
                }

                if (parsedExpectedRevision is Guid guardRev && node.CurrentRevisionId is Guid currentRev && currentRev != guardRev)
                {
                    throw McpToolException.Conflict(
                        "local_delete_remote_edit",
                        "Document content changed remotely since last read; aborting delete.",
                        currentRevisionId: node.CurrentRevisionId);
                }

                var expectedVersion = McpRequestContext.ParseVersionMatch(ifMatch, 'v', node.TreeVersion, "node");
                var now = clock.GetUtcNow();

                var rootQuery = db.FileNodes.Where(item => item.Id == nodeId && item.TreeVersion == expectedVersion && item.DeletedAt == null);
                if (parsedExpectedRevision is Guid guard && node.CurrentRevisionId is not null)
                {
                    rootQuery = rootQuery.Where(item => item.CurrentRevisionId == guard);
                }

                var deletedRoot = await rootQuery.ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.DeletedAt, now)
                    .SetProperty(item => item.TreeVersion, item => item.TreeVersion + 1), ct);
                if (deletedRoot != 1)
                {
                    var latest = await db.FileNodes.AsNoTracking()
                        .Where(item => item.Id == nodeId)
                        .Select(item => new { item.TreeVersion, item.CurrentRevisionId })
                        .SingleOrDefaultAsync(ct);
                    if (parsedExpectedRevision is Guid rev && latest?.CurrentRevisionId != rev)
                    {
                        throw McpToolException.Conflict("local_delete_remote_edit", "Document content changed concurrently.", currentRevisionId: latest?.CurrentRevisionId);
                    }
                    throw McpToolException.RevisionConflict("Node treeVersion changed concurrently.", currentVersion: latest?.TreeVersion);
                }

                FormattableString cmd = $"WITH RECURSIVE descendants AS (SELECT \"Id\" FROM file_nodes WHERE \"ParentId\" = {nodeId} UNION ALL SELECT child.\"Id\" FROM file_nodes child JOIN descendants parent ON child.\"ParentId\" = parent.\"Id\") UPDATE file_nodes SET \"DeletedAt\" = {now}, \"TreeVersion\" = \"TreeVersion\" + 1 WHERE \"Id\" IN (SELECT \"Id\" FROM descendants) AND \"DeletedAt\" IS NULL";
                var deletedDescendants = await db.Database.ExecuteSqlInterpolatedAsync(cmd, ct);
                await FileSearchChunkMaintenance.DeleteSubtreeAsync(db, nodeId, ct);
                await SearchDocs.DeleteFileSubtreeAsync(nodeId, ct);
                await transaction.CommitAsync(ct);

                return new NodeDeletedDto(workspaceId, nodeId, true, 1 + deletedDescendants);
            }, cancellationToken);
        }
        catch (Exception ex) when (SerializableRetry.IsSerializationFailure(ex))
        {
            throw McpToolException.Conflict("tree_conflict", "Concurrent tree modification conflict; retry.");
        }
    }

    private static bool ValidNameForKind(string name, FileNodeKind kind) => kind switch
    {
        FileNodeKind.Folder => true,
        FileNodeKind.Markdown => name.EndsWith(".md", StringComparison.OrdinalIgnoreCase),
        FileNodeKind.Html => name.EndsWith(".html", StringComparison.OrdinalIgnoreCase),
        FileNodeKind.Image => Path.GetExtension(name).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp",
        FileNodeKind.Asset => FileContentValidator.IsAssetName(name) && !FileContentValidator.HasUnsafeName(name),
        _ => false
    };

    private static bool IsUniqueConflict(DbUpdateException exception) =>
        exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };

    private sealed record NodeTreeRow(
        Guid Id,
        Guid ParentId,
        string Name,
        FileNodeKind Kind,
        string Description,
        string[] Tags,
        long TreeVersion,
        Guid? CurrentRevisionId,
        int? RevisionNumber,
        long? Length,
        DateTimeOffset UpdatedAt);

    public sealed record TreeNodeDto(
        Guid NodeId,
        Guid ParentId,
        string Name,
        string Path,
        string Kind,
        string Description,
        string[] Tags,
        long TreeVersion,
        string TreeVersionTag,
        Guid? CurrentRevisionId,
        int? RevisionNumber,
        long? Length,
        DateTimeOffset UpdatedAt,
        bool HasChildren);

    public sealed record TreeGetDto(
        Guid WorkspaceId,
        Guid RootFolderId,
        string BasePath,
        int Depth,
        IReadOnlyList<TreeNodeDto> Nodes);

    public sealed record FolderCreatedDto(
        Guid WorkspaceId,
        Guid NodeId,
        string Path,
        Guid ParentId,
        long TreeVersion,
        string TreeVersionTag,
        bool Created);

    public sealed record NodeMetadataUpdatedDto(
        Guid NodeId,
        string Description,
        string[] Tags,
        long TreeVersion,
        string TreeVersionTag);

    public sealed record NodeMovedDto(
        Guid NodeId,
        Guid ParentId,
        string Name,
        string Path,
        long TreeVersion,
        string TreeVersionTag,
        bool ReferencesMayBreak);

    public sealed record NodeDeletedDto(
        Guid WorkspaceId,
        Guid NodeId,
        bool Deleted,
        int DeletedCount);
}
