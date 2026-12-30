using System.Security.Claims;
using Cairn.Server.Data;
using Cairn.Server.Identity;
using Cairn.Server.Indexing;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Cairn.Server.Files;

public readonly record struct RevisionSource(string Kind, string? ClientId);

public enum CreateNodeStatus
{
    Created,
    ParentNotFound,
    PathConflict,
    TreeConflict
}

public sealed record CreateNodeOutcome(
    CreateNodeStatus Status,
    FileNode? Node = null,
    FileRevision? Revision = null);

public enum AdvanceRevisionStatus
{
    Updated,
    NodeNotFound,
    Conflict,
    TreeConflict
}

public sealed record AdvanceRevisionOutcome(
    AdvanceRevisionStatus Status,
    FileRevision? Revision = null,
    Guid? CurrentRevisionId = null);

/// <summary>
/// 文件新版本写入的统一领域服务：负责分配节点内严格递增 RevisionNumber、
/// 写入来源归因、先写不可变 Blob 失败清理、CAS 原子推进 CurrentRevisionId，
/// 以及同步刷新索引、讨论重锚和分享允许列表。
/// </summary>
public sealed class FileRevisionWriter(
    CairnDbContext db,
    FileTreeService tree,
    IImmutableBlobStore blobs,
    IConfiguration configuration,
    TimeProvider clock,
    LocalIndexWakeupBus? wakeupBus = null,
    SearchDocumentWriter? searchDocs = null)
{
    private SearchDocumentWriter SearchDocs => searchDocs ?? new SearchDocumentWriter(db, CjkBigramSearchTokenizer.Default);
    public const int MaxNoteLength = 200;

    public static string BuildBlobKey(Guid workspaceId, Guid nodeId, Guid revisionId) =>
        $"file/{workspaceId:N}/{nodeId:N}/{revisionId:N}";

    public static RevisionSource ResolveSourceAttribution(ClaimsPrincipal user, string? explicitKind = null)
    {
        var rawClientId = user.FindFirstValue("client_id");
        var clientId = TruncateClientId(rawClientId);
        if (explicitKind is "restore" or "duplicate")
            return new RevisionSource(explicitKind, clientId ?? "web");

        if (McpAuthConstants.HasMcpAuthMethod(user))
            return new RevisionSource("mcp", clientId ?? "mcp");

        if (!string.IsNullOrWhiteSpace(clientId))
        {
            var kind = string.Equals(clientId, DeviceClientRegistration.DesktopClientId, StringComparison.Ordinal)
                ? "desktop"
                : "cli";
            return new RevisionSource(kind, clientId);
        }

        return new RevisionSource("web", "web");
    }

    public static string? NormalizeNote(string? note, out bool tooLong)
    {
        tooLong = false;
        if (string.IsNullOrWhiteSpace(note)) return null;
        var chars = new char[note.Length];
        var count = 0;
        foreach (var ch in note)
        {
            if (ch is '\r' or '\n' or '\t')
            {
                chars[count++] = ' ';
                continue;
            }
            if (char.IsControl(ch)) continue;
            chars[count++] = ch;
        }
        var cleaned = new string(chars, 0, count).Trim();
        if (cleaned.Length == 0) return null;
        if (cleaned.Length > MaxNoteLength)
        {
            tooLong = true;
            return null;
        }
        return cleaned;
    }

    public async Task<CreateNodeOutcome> CreateNewNodeAsync(
        Guid workspaceId,
        Guid? explicitNodeId,
        Guid parentId,
        string name,
        FileNodeKind kind,
        string contentType,
        long length,
        string sha256,
        Guid actorUserId,
        ClaimsPrincipal actorPrincipal,
        Func<string, CancellationToken, Task> writeBlobAsync,
        CancellationToken cancellationToken,
        string? explicitSourceKind = null,
        Guid? restoredFromRevisionId = null,
        string? note = null,
        Func<CancellationToken, Task>? requireExecutionAuthority = null,
        Func<CreateNodeOutcome, CancellationToken, Task>? recordResult = null)
    {
        var now = clock.GetUtcNow();
        var source = ResolveSourceAttribution(actorPrincipal, explicitSourceKind);
        var node = new FileNode
        {
            Id = explicitNodeId ?? Guid.NewGuid(),
            WorkspaceId = workspaceId,
            ParentId = parentId,
            Name = name,
            NormalizedName = FilePath.Normalize(name),
            Kind = kind,
            CreatedAt = now
        };
        var revision = new FileRevision
        {
            FileNodeId = node.Id,
            AuthorUserId = actorUserId,
            RevisionNumber = 1,
            SourceKind = source.Kind,
            SourceClientId = source.ClientId,
            ParentRevisionId = null,
            RestoredFromRevisionId = restoredFromRevisionId,
            Note = note,
            ContentType = contentType,
            Length = length,
            Sha256 = sha256,
            CreatedAt = now
        };
        revision.BlobKey = BuildBlobKey(workspaceId, node.Id, revision.Id);
        node.CurrentRevisionId = revision.Id;

        await writeBlobAsync(revision.BlobKey, cancellationToken);
        var committed = false;
        var shouldWakeIndex = false;
        try
        {
            try
            {
                var outcome = await SerializableRetry.ExecuteAsync(db, async (transaction, ct) =>
                {
                    await FileSearchChunkMaintenance.LockWorkspaceAsync(db, workspaceId, ct);
                    if (requireExecutionAuthority is not null)
                        await requireExecutionAuthority(ct);
                    if (!await db.FileNodes.AnyAsync(item => item.Id == parentId
                            && item.WorkspaceId == workspaceId
                            && item.DeletedAt == null
                            && item.Kind != FileNodeKind.Image
                            && item.Kind != FileNodeKind.Asset, ct))
                        return new CreateNodeOutcome(CreateNodeStatus.ParentNotFound);
                    var placement = await tree.PlacementErrorAsync(workspaceId, parentId, null, ct);
                    if (placement is not null)
                        return new CreateNodeOutcome(placement == "not_found"
                            ? CreateNodeStatus.ParentNotFound : CreateNodeStatus.TreeConflict);

                    node.SortOrder = (await db.FileNodes
                        .Where(item => item.ParentId == parentId && item.DeletedAt == null)
                        .Select(item => (long?)item.SortOrder)
                        .MaxAsync(ct) ?? 0) + 1024;
                    db.FileNodes.Add(node);
                    db.FileRevisions.Add(revision);
                    try
                    {
                        await db.SaveChangesAsync(ct);
                        var quietPeriod = IndexChangePolicy.QuietPeriod(configuration);
                        if (node.Kind is FileNodeKind.Markdown or FileNodeKind.Html)
                        {
                            await FileIndexQueue.EnqueueAsync(db, node.Id, revision.Id, now, quietPeriod, ct);
                            if (revision.RestoredFromRevisionId == null)
                                await Vault.ConsumerWork.Stamp(db, node.Id, revision.Id, node.WorkspaceId, ct);
                            shouldWakeIndex = quietPeriod <= TimeSpan.Zero;
                        }
                        await SearchDocs.UpsertFileNodeAsync(node.Id, ct);

                        if (recordResult is not null)
                            await recordResult(new CreateNodeOutcome(CreateNodeStatus.Created, node, revision), ct);
                        await SerializableRetry.CommitAsync(transaction, ct);
                        committed = true;
                    }
                    catch (DbUpdateException exception) when (UniqueConflict(exception))
                    {
                        return new CreateNodeOutcome(CreateNodeStatus.PathConflict);
                    }
                    return new CreateNodeOutcome(CreateNodeStatus.Created, node, revision);
                }, cancellationToken);
                if (committed && shouldWakeIndex)
                    wakeupBus?.Wake(IndexWakeupLane.FileFast);
                return outcome;
            }
            catch (Exception exception) when (SerializableRetry.IsSerializationFailure(exception))
            {
                return new CreateNodeOutcome(CreateNodeStatus.TreeConflict);
            }
        }
        finally
        {
            if (!committed) await blobs.DeleteAsync(revision.BlobKey, CancellationToken.None);
        }
    }

    public async Task<AdvanceRevisionOutcome> AdvanceExistingAsync(
        Guid workspaceId,
        FileNode node,
        Guid expectedRevisionId,
        string contentType,
        long length,
        string sha256,
        Guid actorUserId,
        ClaimsPrincipal actorPrincipal,
        Func<string, CancellationToken, Task> writeBlobAsync,
        CancellationToken cancellationToken,
        string? explicitSourceKind = null,
        Guid? restoredFromRevisionId = null,
        string? note = null,
        Func<CancellationToken, Task>? requireExecutionAuthority = null,
        Func<AdvanceRevisionOutcome, CancellationToken, Task>? recordResult = null)
    {
        var now = clock.GetUtcNow();
        var source = ResolveSourceAttribution(actorPrincipal, explicitSourceKind);
        var revision = new FileRevision
        {
            FileNodeId = node.Id,
            AuthorUserId = actorUserId,
            SourceKind = source.Kind,
            SourceClientId = source.ClientId,
            ParentRevisionId = expectedRevisionId,
            RestoredFromRevisionId = restoredFromRevisionId,
            Note = note,
            ContentType = contentType,
            Length = length,
            Sha256 = sha256,
            CreatedAt = now
        };
        revision.BlobKey = BuildBlobKey(workspaceId, node.Id, revision.Id);

        await writeBlobAsync(revision.BlobKey, cancellationToken);
        var committed = false;
        var shouldWakeIndex = false;
        try
        {
            try
            {
                var outcome = await SerializableRetry.ExecuteAsync(db, async (transaction, ct) =>
                {
                    await FileSearchChunkMaintenance.LockWorkspaceAsync(db, workspaceId, ct);
                    if (requireExecutionAuthority is not null)
                        await requireExecutionAuthority(ct);
                    if (!await tree.IsActiveNodeAsync(workspaceId, node.Id, ct))
                        return new AdvanceRevisionOutcome(AdvanceRevisionStatus.NodeNotFound);

                    // 先通过 file_nodes 行锁与 CurrentRevisionId CAS 串行化同节点写入，
                    // 再读取当前 MAX(RevisionNumber) 分配严格递增版本号，从根上消除并发撞号。
                    var changed = await db.FileNodes
                        .Where(item => item.Id == node.Id
                            && item.WorkspaceId == workspaceId
                            && item.DeletedAt == null
                            && item.CurrentRevisionId == expectedRevisionId)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(item => item.CurrentRevisionId, revision.Id), ct);
                    if (changed != 1)
                    {
                        if (!await tree.IsActiveNodeAsync(workspaceId, node.Id, ct))
                            return new AdvanceRevisionOutcome(AdvanceRevisionStatus.NodeNotFound);
                        var latest = await db.FileNodes.AsNoTracking()
                            .Where(item => item.Id == node.Id)
                            .Select(item => item.CurrentRevisionId)
                            .SingleOrDefaultAsync(ct);
                        return new AdvanceRevisionOutcome(AdvanceRevisionStatus.Conflict, CurrentRevisionId: latest);
                    }

                    var maxNumber = await db.FileRevisions
                        .Where(item => item.FileNodeId == node.Id)
                        .Select(item => (int?)item.RevisionNumber)
                        .MaxAsync(ct) ?? 0;
                    revision.RevisionNumber = maxNumber + 1;
                    db.FileRevisions.Add(revision);
                    await db.SaveChangesAsync(ct);

                    var quietPeriod = IndexChangePolicy.QuietPeriod(configuration);
                    if (node.Kind is FileNodeKind.Markdown or FileNodeKind.Html)
                    {
                        await FileIndexQueue.EnqueueAsync(db, node.Id, revision.Id, now, quietPeriod, ct);
                        if (revision.RestoredFromRevisionId == null)
                            await Vault.ConsumerWork.Stamp(db, node.Id, revision.Id, node.WorkspaceId, ct);
                        shouldWakeIndex = quietPeriod <= TimeSpan.Zero;
                    }
                    // 新 revision 使该节点所有批注的锚点缓存失效；原锚点坐标保持不变（ADR-0003 A9）。
                    await db.DiscussionThreads
                        .Where(item => item.FileNodeId == node.Id && item.AnchorCheckedRevisionId != null)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(item => item.AnchorCheckedRevisionId, (Guid?)null), ct);

                    await ShareAssetScope.RefreshOwnerShareAllowlistsAsync(db, tree, blobs, workspaceId, node,
                        revision.BlobKey, actorUserId, ct);
                    await SearchDocs.UpsertFileNodeAsync(node.Id, ct);

                    var result = new AdvanceRevisionOutcome(AdvanceRevisionStatus.Updated, Revision: revision);
                    if (recordResult is not null) await recordResult(result, ct);
                    await SerializableRetry.CommitAsync(transaction, ct);
                    committed = true;
                    return result;
                }, cancellationToken);
                if (committed && shouldWakeIndex)
                    wakeupBus?.Wake(IndexWakeupLane.FileFast);
                return outcome;
            }
            catch (Exception exception) when (SerializableRetry.IsSerializationFailure(exception))
            {
                return new AdvanceRevisionOutcome(AdvanceRevisionStatus.TreeConflict);
            }
        }
        finally
        {
            if (!committed) await blobs.DeleteAsync(revision.BlobKey, CancellationToken.None);
        }
    }

    private static string? TruncateClientId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= 256 ? trimmed : trimmed[..256];
    }

    private static bool UniqueConflict(DbUpdateException exception) =>
        exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };
}
