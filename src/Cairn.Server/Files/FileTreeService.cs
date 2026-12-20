using Cairn.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Files;

public sealed class FileTreeService(CairnDbContext db, TimeProvider clock)
{
    internal const int MaximumAncestorNodes = 64;
    public async Task<FileNode> EnsureRootAsync(Guid workspaceId, CancellationToken cancellationToken)
    {
        var existing = await db.FileNodes.AsNoTracking().SingleOrDefaultAsync(item => item.WorkspaceId == workspaceId
            && item.ParentId == null, cancellationToken);
        if (existing is not null) return existing;
        var id = Guid.NewGuid();
        var now = clock.GetUtcNow();
        FormattableString command = $"""
            INSERT INTO file_nodes ("Id", "WorkspaceId", "Name", "NormalizedName", "Description", "Tags", "Kind", "TreeVersion", "SortOrder", "CreatedAt")
            VALUES ({id}, {workspaceId}, '', '', '', ARRAY[]::text[], 0, 0, 0, {now})
            ON CONFLICT DO NOTHING
            """;
        await db.Database.ExecuteSqlInterpolatedAsync(command, cancellationToken);
        return await db.FileNodes.AsNoTracking().SingleAsync(item => item.WorkspaceId == workspaceId
            && item.ParentId == null, cancellationToken);
    }

    public async Task<FileNode?> ResolveAsync(Guid workspaceId, IReadOnlyList<string> segments,
        CancellationToken cancellationToken)
    {
        var current = await EnsureRootAsync(workspaceId, cancellationToken);
        foreach (var segment in segments)
        {
            var normalized = FilePath.Normalize(segment);
            current = await db.FileNodes.AsNoTracking().SingleOrDefaultAsync(item => item.WorkspaceId == workspaceId
                && item.ParentId == current.Id && item.NormalizedName == normalized
                && item.DeletedAt == null, cancellationToken);
            if (current is null) return null;
        }
        return current;
    }

    public async Task<bool> IsActiveNodeAsync(Guid workspaceId, Guid nodeId, CancellationToken cancellationToken)
    {
        Guid? current = nodeId;
        for (var depth = 0; current is Guid id && depth < MaximumAncestorNodes; depth++)
        {
            var row = await db.FileNodes.AsNoTracking()
                .Where(item => item.Id == id && item.WorkspaceId == workspaceId && item.DeletedAt == null)
                .Select(item => new { item.Id, item.ParentId })
                .SingleOrDefaultAsync(cancellationToken);
            if (row is null) return false;
            if (row.ParentId is null) return true;
            current = row.ParentId;
        }
        return false;
    }

    internal Task<string?> PlacementErrorAsync(Guid workspaceId, Guid parentId, Guid? nodeId, CancellationToken ct) =>
        db.Database.SqlQuery<string?>($"""
            WITH RECURSIVE parents AS (
                SELECT "Id", "ParentId", 1 AS depth FROM file_nodes
                WHERE "Id" = {parentId} AND "WorkspaceId" = {workspaceId} AND "DeletedAt" IS NULL
                UNION ALL
                SELECT p."Id", p."ParentId", a.depth + 1
                FROM parents a JOIN file_nodes p ON p."Id" = a."ParentId"
                WHERE p."WorkspaceId" = {workspaceId} AND p."DeletedAt" IS NULL AND a.depth < {MaximumAncestorNodes}
            ), descendants AS (
                SELECT "Id", 1 AS depth FROM file_nodes WHERE "Id" = {nodeId} AND "WorkspaceId" = {workspaceId}
                UNION ALL
                SELECT n."Id", d.depth + 1
                FROM descendants d JOIN file_nodes n ON n."ParentId" = d."Id"
                WHERE n."WorkspaceId" = {workspaceId} AND n."DeletedAt" IS NULL AND d.depth < {MaximumAncestorNodes}
            )
            SELECT CASE
                WHEN EXISTS (SELECT 1 FROM parents WHERE "Id" = {nodeId}) THEN 'folder_cycle'
                WHEN NOT EXISTS (SELECT 1 FROM parents WHERE "ParentId" IS NULL) THEN 'not_found'
                WHEN (SELECT max(depth) FROM parents) + (SELECT coalesce(max(depth), 1) FROM descendants)
                    > {MaximumAncestorNodes} THEN 'tree_depth_exceeded'
                ELSE NULL
            END AS "Value"
            """).SingleAsync(ct);

    /// <summary>
    /// Resolves the authorized canonical path (root-relative segments joined by <c>/</c>) of one
    /// node in a single recursive CTE, so a cold deep link can resolve identity and location in one
    /// request instead of walking each ancestor with its own round trip. Returns <c>null</c> when the
    /// node is missing, any ancestor is soft-deleted, or the chain is broken/cyclic (SOL-R2-04).
    /// </summary>
    public async Task<string?> CanonicalPathAsync(Guid workspaceId, Guid nodeId,
        CancellationToken cancellationToken)
    {
        var rows = await db.Database.SqlQuery<CanonicalPathRow>($"""
            WITH RECURSIVE chain AS (
                SELECT "Id", "ParentId", "Name", "DeletedAt", 0 AS depth
                FROM file_nodes WHERE "Id" = {nodeId} AND "WorkspaceId" = {workspaceId}
                UNION ALL
                SELECT parent."Id", parent."ParentId", parent."Name", parent."DeletedAt", child.depth + 1
                FROM file_nodes parent
                JOIN chain child ON parent."Id" = child."ParentId"
                WHERE parent."WorkspaceId" = {workspaceId} AND child.depth < {MaximumAncestorNodes - 1}
            )
            SELECT "Name", "ParentId", "DeletedAt", depth FROM chain ORDER BY depth DESC
            """).ToListAsync(cancellationToken);
        if (rows.Count == 0 || rows.Any(row => row.DeletedAt is not null)) return null;
        // Root-first order: the first row must be the workspace root and the last must be the node.
        if (rows[0].ParentId is not null) return null;
        var names = new List<string>(rows.Count - 1);
        for (var index = 1; index < rows.Count; index++)
        {
            var row = rows[index];
            if (row.ParentId is null) return null;
            names.Add(row.Name);
        }
        return string.Join('/', names);
    }

    private sealed class CanonicalPathRow
    {
        public string Name { get; set; } = string.Empty;
        public Guid? ParentId { get; set; }
        public DateTimeOffset? DeletedAt { get; set; }
        public int Depth { get; set; }
    }
}
