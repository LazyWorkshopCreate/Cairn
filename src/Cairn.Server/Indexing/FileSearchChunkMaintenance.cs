using Cairn.Server.Data;
using Cairn.Server.Files;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Indexing;

internal static class FileSearchChunkMaintenance
{
    internal const string NoChunksErrorCode = "no_chunks";

    internal static Task LockWorkspaceAsync(CairnDbContext db, Guid workspaceId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"cairn-index:" + workspaceId.ToString("D")}, 0))", ct);

    internal static async Task<int> ReplaceAsync(CairnDbContext db, FileNode node, Guid revisionId, string source,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        await DeleteFileAsync(db, node.Id, cancellationToken);
        if (node.Kind is not (FileNodeKind.Markdown or FileNodeKind.Html)) return 0;
        var chunks = MarkdownHtmlChunker.Chunk(source, node.Kind);
        if (chunks.Count == 0) return 0;
        db.FileSearchChunks.AddRange(chunks.Select(chunk => new FileSearchChunk
        {
            Id = Guid.NewGuid(),
            WorkspaceId = node.WorkspaceId,
            FileNodeId = node.Id,
            RevisionId = revisionId,
            ChunkIndex = chunk.Index,
            HeadingPath = chunk.HeadingPath,
            ContentText = chunk.ContentText,
            ContentSha256 = chunk.ContentSha256,
            ByteLength = chunk.ByteLength,
            UpdatedAt = now
        }));
        await db.SaveChangesAsync(cancellationToken);
        return chunks.Count;
    }

    internal static Task DeleteFileAsync(CairnDbContext db, Guid fileNodeId, CancellationToken cancellationToken) =>
        db.FileSearchChunks.Where(row => row.FileNodeId == fileNodeId).ExecuteDeleteAsync(cancellationToken);

    internal static Task DeleteFilesAsync(CairnDbContext db, IReadOnlyCollection<Guid> fileNodeIds,
        CancellationToken cancellationToken) => fileNodeIds.Count == 0
        ? Task.CompletedTask
        : db.FileSearchChunks.Where(row => fileNodeIds.Contains(row.FileNodeId)).ExecuteDeleteAsync(cancellationToken);

    internal static Task DeleteWorkspaceAsync(CairnDbContext db, Guid workspaceId, CancellationToken cancellationToken) =>
        db.FileSearchChunks.Where(row => row.WorkspaceId == workspaceId).ExecuteDeleteAsync(cancellationToken);

    internal static Task DeleteSubtreeAsync(CairnDbContext db, Guid rootId, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM file_search_chunks AS chunk
            USING (
                WITH RECURSIVE descendants AS (
                    SELECT "Id" FROM file_nodes WHERE "Id" = {rootId}
                    UNION ALL
                    SELECT child."Id" FROM file_nodes child
                    JOIN descendants parent ON child."ParentId" = parent."Id"
                )
                SELECT "Id" FROM descendants
            ) AS doomed
            WHERE chunk."FileNodeId" = doomed."Id"
            """, cancellationToken);
}
