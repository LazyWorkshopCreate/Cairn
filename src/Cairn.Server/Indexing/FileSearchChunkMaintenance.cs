using Cairn.Server.Data;
using Cairn.Server.Files;
using Microsoft.EntityFrameworkCore;
using NpgsqlTypes;

namespace Cairn.Server.Indexing;

internal static class FileSearchChunkMaintenance
{
    internal const string NoChunksErrorCode = "no_chunks";
    internal const int MaxHeadingTokens = 256;
    internal const int MaxContentTokens = 3840;

    internal readonly record struct ChunkDiffStats(int Total, int Inserted, int Updated, int Deleted, int Unchanged);

    private sealed record ExistingChunk(
        Guid Id,
        Guid RevisionId,
        int ChunkIndex,
        string ContentSha256,
        bool HasTokenizedVector);

    internal static Task LockWorkspaceAsync(CairnDbContext db, Guid workspaceId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"cairn-index:" + workspaceId.ToString("D")}, 0))", ct);

    internal static Task<int> ReplaceAsync(CairnDbContext db, FileNode node, Guid revisionId, string source,
        DateTimeOffset now, CancellationToken cancellationToken, ISearchTokenizer? tokenizer = null) =>
        node.Kind is not (FileNodeKind.Markdown or FileNodeKind.Html)
            ? DeleteAndReturnZeroAsync(db, node.Id, cancellationToken)
            : ReplaceAsync(db, node, revisionId, MarkdownHtmlParser.Parse(source, node.Kind).Chunks, now, cancellationToken, tokenizer);

    internal static async Task<int> ReplaceAsync(CairnDbContext db, FileNode node, Guid revisionId,
        IReadOnlyList<MarkdownHtmlChunker.TextChunk> chunks, DateTimeOffset now, CancellationToken cancellationToken,
        ISearchTokenizer? tokenizer = null)
    {
        var stats = await ReplaceWithStatsAsync(db, node, revisionId, chunks, now, cancellationToken, tokenizer);
        return stats.Total;
    }

    internal static async Task<ChunkDiffStats> ReplaceWithStatsAsync(
        CairnDbContext db,
        FileNode node,
        Guid revisionId,
        IReadOnlyList<MarkdownHtmlChunker.TextChunk> chunks,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        ISearchTokenizer? tokenizer = null)
    {
        if (node.Kind is not (FileNodeKind.Markdown or FileNodeKind.Html) || chunks.Count == 0)
        {
            var deleted = await DeleteFileAsync(db, node.Id, cancellationToken);
            return new ChunkDiffStats(0, 0, 0, deleted, 0);
        }

        var activeTokenizer = tokenizer ?? CjkBigramSearchTokenizer.Default;
        var existing = await db.FileSearchChunks.AsNoTracking()
            .Where(row => row.FileNodeId == node.Id)
            .Select(row => new ExistingChunk(
                row.Id,
                row.RevisionId,
                row.ChunkIndex,
                row.ContentSha256,
                row.TokenizedVector != null))
            .ToListAsync(cancellationToken);

        var byHash = new Dictionary<string, List<ExistingChunk>>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in existing)
        {
            var hash = row.ContentSha256.Trim();
            if (!byHash.TryGetValue(hash, out var list))
            {
                list = [];
                byHash[hash] = list;
            }
            list.Add(row);
        }

        var matchedExistingIds = new HashSet<Guid>();
        var unchanged = 0;
        var revisionOnlyUpdateIds = new List<Guid>();
        var shiftedOrBackfill = new List<(ExistingChunk Existing, MarkdownHtmlChunker.TextChunk Incoming)>();
        var toInsert = new List<MarkdownHtmlChunker.TextChunk>();
        var unmatchedIncoming = new List<MarkdownHtmlChunker.TextChunk>();

        // Pass 1: exact (ContentSha256, ChunkIndex) matches so unchanged chunks stay in place with identical Ids.
        foreach (var chunk in chunks)
        {
            var match = TakeMatch(byHash, chunk.ContentSha256, chunk.Index, revisionId, exactIndexOnly: true);
            if (match is null)
            {
                unmatchedIncoming.Add(chunk);
                continue;
            }
            matchedExistingIds.Add(match.Id);
            ClassifyMatch(match, chunk, revisionId, ref unchanged, revisionOnlyUpdateIds, shiftedOrBackfill);
        }

        // Pass 2: shifted matches by ContentSha256.
        foreach (var chunk in unmatchedIncoming)
        {
            var match = TakeMatch(byHash, chunk.ContentSha256, chunk.Index, revisionId, exactIndexOnly: false);
            if (match is null)
            {
                toInsert.Add(chunk);
                continue;
            }
            matchedExistingIds.Add(match.Id);
            ClassifyMatch(match, chunk, revisionId, ref unchanged, revisionOnlyUpdateIds, shiftedOrBackfill);
        }

        var toDeleteIds = existing
            .Where(row => !matchedExistingIds.Contains(row.Id))
            .Select(row => row.Id)
            .ToList();

        var ownTx = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;
        try
        {
            var deletedCount = 0;
            if (toDeleteIds.Count > 0)
            {
                deletedCount = await db.FileSearchChunks
                    .Where(row => toDeleteIds.Contains(row.Id))
                    .ExecuteDeleteAsync(cancellationToken);
            }

            var updatedCount = 0;

            // Two-phase temporary-index shift BEFORE revisionOnlyUpdateIds avoids unique index collisions
            // on (FileNodeId, RevisionId, ChunkIndex) for both same-revision and mixed-revision shifts
            // while preserving existing chunk Ids.
            var incomingTargetIndices = shiftedOrBackfill
                .Where(item => !(item.Existing.RevisionId == revisionId && item.Existing.ChunkIndex == item.Incoming.Index))
                .Select(item => item.Incoming.Index)
                .ToHashSet();
            foreach (var revOnlyId in revisionOnlyUpdateIds)
            {
                var match = existing.First(row => row.Id == revOnlyId);
                incomingTargetIndices.Add(match.ChunkIndex);
            }

            var maxIndex = existing.Count == 0 ? 0 : existing.Max(row => row.ChunkIndex);
            var tempBase = Math.Max(1_000_000, Math.Max(maxIndex, chunks.Count) + 1_000);
            var tempSlot = 0;
            foreach (var (oldRow, incoming) in shiftedOrBackfill)
            {
                if (oldRow.RevisionId == revisionId
                    && oldRow.ChunkIndex != incoming.Index
                    && incomingTargetIndices.Contains(oldRow.ChunkIndex))
                {
                    var tempIndex = tempBase + tempSlot++;
                    await db.FileSearchChunks
                        .Where(row => row.Id == oldRow.Id)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(row => row.ChunkIndex, tempIndex), cancellationToken);
                }
            }

            if (revisionOnlyUpdateIds.Count > 0)
            {
                updatedCount += await db.FileSearchChunks
                    .Where(row => revisionOnlyUpdateIds.Contains(row.Id))
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(row => row.RevisionId, revisionId)
                        .SetProperty(row => row.UpdatedAt, now), cancellationToken);
            }

            foreach (var (oldRow, incoming) in shiftedOrBackfill)
            {
                if (oldRow.HasTokenizedVector)
                {
                    updatedCount += await db.FileSearchChunks
                        .Where(row => row.Id == oldRow.Id)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(row => row.RevisionId, revisionId)
                            .SetProperty(row => row.ChunkIndex, incoming.Index)
                            .SetProperty(row => row.UpdatedAt, now), cancellationToken);
                }
                else
                {
                    var vector = BuildChunkVector(activeTokenizer, incoming.HeadingPath, incoming.ContentText);
                    updatedCount += await db.FileSearchChunks
                        .Where(row => row.Id == oldRow.Id)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(row => row.RevisionId, revisionId)
                            .SetProperty(row => row.ChunkIndex, incoming.Index)
                            .SetProperty(row => row.TokenizedVector, vector)
                            .SetProperty(row => row.UpdatedAt, now), cancellationToken);
                }
            }

            if (toInsert.Count > 0)
            {
                db.FileSearchChunks.AddRange(toInsert.Select(chunk => new FileSearchChunk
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
                    TokenizedVector = BuildChunkVector(activeTokenizer, chunk.HeadingPath, chunk.ContentText),
                    UpdatedAt = now
                }));
                await db.SaveChangesAsync(cancellationToken);
            }

            if (ownTx is not null)
                await ownTx.CommitAsync(cancellationToken);

            return new ChunkDiffStats(chunks.Count, toInsert.Count, updatedCount, deletedCount, unchanged);
        }
        finally
        {
            if (ownTx is not null)
                await ownTx.DisposeAsync();
        }
    }

    internal static async Task<int> BackfillNullVectorsAsync(
        CairnDbContext db,
        Guid fileNodeId,
        Guid revisionId,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        ISearchTokenizer? tokenizer = null)
    {
        var activeTokenizer = tokenizer ?? CjkBigramSearchTokenizer.Default;
        var pending = await db.FileSearchChunks.AsNoTracking()
            .Where(row => row.FileNodeId == fileNodeId && row.RevisionId == revisionId && row.TokenizedVector == null)
            .Select(row => new { row.Id, row.HeadingPath, row.ContentText })
            .ToListAsync(cancellationToken);
        var updated = 0;
        foreach (var row in pending)
        {
            var vector = BuildChunkVector(activeTokenizer, row.HeadingPath, row.ContentText);
            updated += await db.FileSearchChunks
                .Where(c => c.Id == row.Id && c.TokenizedVector == null)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(c => c.TokenizedVector, vector)
                    .SetProperty(c => c.UpdatedAt, now), cancellationToken);
        }
        return updated;
    }

    internal static NpgsqlTsVector BuildChunkVector(ISearchTokenizer tokenizer, string headingPath, string contentText) =>
        CjkBigramSearchTokenizer.BuildWeightedTsVector(
            tokenizer,
            ('B', headingPath, MaxHeadingTokens),
            ('D', contentText, MaxContentTokens));

    private static ExistingChunk? TakeMatch(
        Dictionary<string, List<ExistingChunk>> byHash,
        string sha256,
        int targetIndex,
        Guid targetRevisionId,
        bool exactIndexOnly)
    {
        if (!byHash.TryGetValue(sha256, out var candidates) || candidates.Count == 0)
            return null;

        var pick = -1;
        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            if (candidate.ChunkIndex == targetIndex)
            {
                pick = i;
                if (candidate.RevisionId == targetRevisionId && candidate.HasTokenizedVector)
                    break;
            }
        }

        if (pick < 0)
        {
            if (exactIndexOnly)
                return null;
            pick = 0;
        }

        var selected = candidates[pick];
        candidates.RemoveAt(pick);
        return selected;
    }

    private static void ClassifyMatch(
        ExistingChunk existing,
        MarkdownHtmlChunker.TextChunk incoming,
        Guid revisionId,
        ref int unchanged,
        List<Guid> revisionOnlyUpdateIds,
        List<(ExistingChunk Existing, MarkdownHtmlChunker.TextChunk Incoming)> shiftedOrBackfill)
    {
        if (existing.RevisionId == revisionId && existing.ChunkIndex == incoming.Index && existing.HasTokenizedVector)
        {
            unchanged++;
            return;
        }
        if (existing.RevisionId != revisionId && existing.ChunkIndex == incoming.Index && existing.HasTokenizedVector)
        {
            revisionOnlyUpdateIds.Add(existing.Id);
            return;
        }
        shiftedOrBackfill.Add((existing, incoming));
    }

    private static async Task<int> DeleteAndReturnZeroAsync(CairnDbContext db, Guid fileNodeId, CancellationToken cancellationToken)
    {
        await DeleteFileAsync(db, fileNodeId, cancellationToken);
        return 0;
    }

    internal static Task<int> DeleteFileAsync(CairnDbContext db, Guid fileNodeId, CancellationToken cancellationToken) =>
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
