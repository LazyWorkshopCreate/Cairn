using System.Text;
using Cairn.Server.Workspaces;
using Cairn.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Files;

/// <summary>
/// 公开分享链路的资产访问作用域校验与单页跨目录白名单提取。
/// </summary>
public static class ShareAssetScope
{
    internal static Task<int> OrderWithPrivateWritesAsync(CairnDbContext db, Guid workspaceId, Guid actor, CancellationToken ct) =>
        // Updating the workspace row invalidates an older serializable snapshot of its share audience.
        db.Workspaces.Where(item => item.Id == workspaceId && item.OwnerUserId == actor)
            .ExecuteUpdateAsync(set => set.SetProperty(item => item.MetadataVersion, item => item.MetadataVersion), ct);

    public static async Task<Guid[]> ExtractAllowedAssetIdsAsync(CairnDbContext db, FileTreeService tree,
        IImmutableBlobStore blobs, FileNode page, string blobKey, CancellationToken cancellationToken)
    {
        if (page.Kind is not (FileNodeKind.Markdown or FileNodeKind.Html) || page.DeletedAt is not null)
            return [];
        var path = await ResolveActivePathAsync(db, page.WorkspaceId, page, cancellationToken);
        if (path is null) return [];
        byte[] bytes;
        try { bytes = await blobs.ReadAsync(blobKey, cancellationToken); }
        catch (FileNotFoundException) { return []; }

        var ids = new HashSet<Guid>();
        await PreviewHtmlBuilder.RenderContentAsync(Encoding.UTF8.GetString(bytes), page.Kind, path,
            page.WorkspaceId, async assetPath =>
            {
                var asset = await tree.ResolveAsync(page.WorkspaceId, assetPath, cancellationToken);
                if (asset is not { Kind: FileNodeKind.Image or FileNodeKind.Asset, CurrentRevisionId: not null }
                    || asset.DeletedAt is not null) return false;
                ids.Add(asset.Id);
                return true;
            });
        return ids.Count == 0 ? [] : [.. ids.OrderBy(id => id)];
    }

    public static async Task RefreshOwnerShareAllowlistsAsync(CairnDbContext db, FileTreeService tree,
        IImmutableBlobStore blobs, Guid workspaceId, FileNode page, string blobKey,
        Guid actorUserId, CancellationToken cancellationToken)
    {
        if (page.Kind is not (FileNodeKind.Markdown or FileNodeKind.Html)) return;
        var isManager = await WorkspaceAccessService.ReadableBy(db, actorUserId)
            .AnyAsync(item => item.Id == workspaceId, cancellationToken);
        if (!isManager) return;
        var links = await db.FileShareLinks
            .Where(item => item.WorkspaceId == workspaceId && item.FileNodeId == page.Id
                && !item.IncludeSubpages && item.DisabledAt == null)
            .ToListAsync(cancellationToken);
        if (links.Count == 0) return;
        var allowed = await ExtractAllowedAssetIdsAsync(db, tree, blobs, page, blobKey, cancellationToken);
        foreach (var link in links) link.AllowedAssetNodeIds = allowed;
        await db.SaveChangesAsync(cancellationToken);
    }

    public static async Task<bool> IsAssetInScopeAsync(CairnDbContext db, FileShareLink link,
        FileNode page, FileNode asset, CancellationToken cancellationToken)
    {
        if (asset.WorkspaceId != link.WorkspaceId || asset.DeletedAt is not null
            || asset.CurrentRevisionId is null || asset.Kind is not (FileNodeKind.Image or FileNodeKind.Asset))
            return false;

        var ancestors = await GetActiveAncestorIdsAsync(db, link.WorkspaceId, asset, cancellationToken);
        if (ancestors is null) return false;

        if (link.IncludeSubpages)
            return asset.Id == link.FileNodeId || ancestors.Contains(link.FileNodeId);

        if (asset.Id == link.FileNodeId || asset.Id == page.Id || ancestors.Contains(link.FileNodeId))
            return true;

        if (page.ParentId is { } parentId && ancestors.Count > 0)
        {
            var pageParent = await db.FileNodes.AsNoTracking().SingleOrDefaultAsync(
                item => item.Id == parentId && item.WorkspaceId == link.WorkspaceId && item.DeletedAt == null,
                cancellationToken);
            if (pageParent is not null && pageParent.ParentId is not null
                && (asset.ParentId == parentId || (ancestors.Count >= 2 && ancestors[1] == parentId)))
                return true;
        }

        return Array.IndexOf(link.AllowedAssetNodeIds, asset.Id) >= 0;
    }

    internal static async Task<string[]?> ResolveActivePathAsync(CairnDbContext db, Guid workspaceId,
        FileNode node, CancellationToken cancellationToken)
    {
        if (node.ParentId is null) return null;
        var names = new List<string> { node.Name };
        var seen = new HashSet<Guid> { node.Id };
        var currentParentId = node.ParentId;
        for (var depth = 0; depth < 128 && currentParentId is { } parentId; depth++)
        {
            if (!seen.Add(parentId)) return null;
            var parent = await db.FileNodes.AsNoTracking().SingleOrDefaultAsync(
                item => item.Id == parentId && item.WorkspaceId == workspaceId && item.DeletedAt == null,
                cancellationToken);
            if (parent is null) return null;
            if (parent.ParentId is null) return [.. names];
            names.Insert(0, parent.Name);
            currentParentId = parent.ParentId;
        }
        return null;
    }

    internal static async Task<List<Guid>?> GetActiveAncestorIdsAsync(CairnDbContext db, Guid workspaceId,
        FileNode node, CancellationToken cancellationToken)
    {
        var ancestors = new List<Guid>();
        var seen = new HashSet<Guid> { node.Id };
        var currentParentId = node.ParentId;
        for (var depth = 0; depth < 128; depth++)
        {
            if (currentParentId is not { } parentId) return ancestors;
            if (!seen.Add(parentId)) return null;
            var parent = await db.FileNodes.AsNoTracking().SingleOrDefaultAsync(
                item => item.Id == parentId && item.WorkspaceId == workspaceId && item.DeletedAt == null,
                cancellationToken);
            if (parent is null) return null;
            ancestors.Add(parent.Id);
            currentParentId = parent.ParentId;
        }
        return null;
    }
}
