using System.Text;
using AngleSharp.Html.Parser;
using Cairn.Server.Data;
using Cairn.Server.Workspaces;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Files;

public enum FileLinkAuditError
{
    None,
    InvalidScope,
    InvalidLimit,
    ScopeNotFound,
    UnsupportedNodeKind
}

public sealed record FileLinkAuditOutcome(FileLinkAuditError Error, FileLinkAuditResponse? Response);

public sealed record FileLinkAuditResponse(
    Guid WorkspaceId,
    string Scope,
    Guid? RootNodeId,
    int ScannedDocuments,
    int TotalLinksChecked,
    int ValidLinkCount,
    int BrokenLinkCount,
    bool Truncated,
    IReadOnlyList<FileLinkAuditUnreadableNode> UnreadableNodes,
    IReadOnlyList<FileLinkAuditBrokenLink> BrokenLinks,
    IReadOnlyList<FileLinkAuditValidLink> ValidLinks,
    IReadOnlyList<FileLinkAuditBacklink> Backlinks);

public sealed record FileLinkAuditUnreadableNode(Guid NodeId, string Path, string Reason);

public sealed record FileLinkAuditBrokenLink(
    Guid SourceNodeId,
    string SourcePath,
    string LinkKind,
    string RawTarget,
    string? ResolvedPath,
    string Reason);

public sealed record FileLinkAuditValidLink(
    Guid SourceNodeId,
    string SourcePath,
    string LinkKind,
    string RawTarget,
    Guid TargetWorkspaceId,
    Guid TargetNodeId,
    string TargetPath);

public sealed record FileLinkAuditBacklink(
    Guid TargetNodeId,
    string TargetPath,
    int IncomingCount,
    IReadOnlyList<FileLinkAuditBacklinkSource> Sources);

public sealed record FileLinkAuditBacklinkSource(Guid SourceNodeId, string SourcePath);

public sealed record FileLinkAuditExtractedLink(string RawTarget, string LinkKind);

public enum FileLinkAuditRelativeStatus
{
    Ignored,
    InvalidPath,
    PathEscapesRoot,
    Resolved
}

public sealed record FileLinkAuditRelativeResult(
    FileLinkAuditRelativeStatus Status,
    string? ResolvedPath,
    string[]? Segments);

public sealed record FileLinkAuditNode(
    Guid Id,
    Guid? ParentId,
    string Name,
    FileNodeKind Kind,
    Guid? CurrentRevisionId,
    bool IsDeleted);

public sealed record FileLinkAuditNodeInfo(
    Guid Id,
    Guid? ParentId,
    string Name,
    FileNodeKind Kind,
    Guid? CurrentRevisionId,
    bool IsActive,
    string Path,
    string NormalizedPath,
    IReadOnlyList<Guid>? ChainIds)
{
    public bool IsDocument => Kind is FileNodeKind.Markdown or FileNodeKind.Html;
}

public sealed record FileLinkAuditPathMatch(
    string? Reason,
    string? ResolvedPath,
    Guid? TargetNodeId,
    string? TargetPath);

/// <summary>
/// Immutable in-memory view of a workspace tree (including soft-deleted rows), rebuilt from a single
/// bulk query. Canonical paths and active flags are derived from the root with the shared 64-level cap.
/// </summary>
public sealed record FileLinkAuditTree(
    IReadOnlyDictionary<Guid, FileLinkAuditNodeInfo> Nodes,
    IReadOnlyDictionary<string, FileLinkAuditNodeInfo> ActiveByPath,
    IReadOnlySet<string> InactivePaths)
{
    public static FileLinkAuditTree Build(IReadOnlyList<FileLinkAuditNode> rows)
    {
        var byId = rows.ToDictionary(row => row.Id);
        var nodes = new Dictionary<Guid, FileLinkAuditNodeInfo>(rows.Count);
        var activeByPath = new Dictionary<string, FileLinkAuditNodeInfo>(StringComparer.Ordinal);
        var inactivePaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows.OrderBy(row => row.Id))
        {
            var chain = BuildChain(row, byId);
            if (chain is null)
            {
                nodes[row.Id] = new FileLinkAuditNodeInfo(row.Id, row.ParentId, row.Name, row.Kind,
                    row.CurrentRevisionId, false, string.Empty, string.Empty, null);
                continue;
            }
            var rootFirst = chain.AsEnumerable().Reverse().ToArray();
            var segments = rootFirst.Skip(1).Select(item => item.Name).ToArray();
            var path = string.Join('/', segments);
            var normalizedPath = FileLinkAuditService.NormalizePath(segments);
            var isActive = rootFirst.All(item => !item.IsDeleted);
            var info = new FileLinkAuditNodeInfo(row.Id, row.ParentId, row.Name, row.Kind,
                row.CurrentRevisionId, isActive, path, normalizedPath, rootFirst.Select(item => item.Id).ToArray());
            nodes[row.Id] = info;
            if (isActive) activeByPath[normalizedPath] = info;
            else inactivePaths.Add(normalizedPath);
        }
        return new FileLinkAuditTree(nodes, activeByPath, inactivePaths);
    }

    public FileLinkAuditPathMatch MatchPath(IReadOnlyList<string> segments, string linkKind)
    {
        var normalized = FileLinkAuditService.NormalizePath(segments);
        if (ActiveByPath.TryGetValue(normalized, out var active))
        {
            if (linkKind == FileLinkAuditService.MediaKind && active.Kind == FileNodeKind.Folder)
                return new FileLinkAuditPathMatch(FileLinkAuditService.ReasonKindMismatch,
                    active.Path, null, null);
            return new FileLinkAuditPathMatch(null, null, active.Id, active.Path);
        }
        return InactivePaths.Contains(normalized)
            ? new FileLinkAuditPathMatch(FileLinkAuditService.ReasonTargetDeleted, null, null, null)
            : new FileLinkAuditPathMatch(FileLinkAuditService.ReasonTargetNotFound, null, null, null);
    }

    public static FileLinkAuditPathMatch MatchDeepLink(
        Guid targetWorkspaceId,
        Guid targetNodeId,
        Guid currentWorkspaceId,
        FileLinkAuditTree currentTree,
        IReadOnlyDictionary<Guid, FileLinkAuditTree> readableTrees)
    {
        var tree = targetWorkspaceId == currentWorkspaceId
            ? currentTree
            : readableTrees.GetValueOrDefault(targetWorkspaceId);
        if (tree is null || !tree.Nodes.TryGetValue(targetNodeId, out var info) || info.ParentId is null)
            return new FileLinkAuditPathMatch(FileLinkAuditService.ReasonTargetNotFound, null, null, null);
        if (!info.IsActive)
            return new FileLinkAuditPathMatch(FileLinkAuditService.ReasonTargetDeleted,
                info.Path.Length == 0 ? null : info.Path, null, null);
        return new FileLinkAuditPathMatch(null, null, targetNodeId, info.Path);
    }

    private static List<FileLinkAuditNode>? BuildChain(
        FileLinkAuditNode node, IReadOnlyDictionary<Guid, FileLinkAuditNode> byId)
    {
        var chain = new List<FileLinkAuditNode>();
        var seen = new HashSet<Guid>();
        var current = node;
        while (true)
        {
            if (!seen.Add(current.Id) || chain.Count >= FileTreeService.MaximumAncestorNodes) return null;
            chain.Add(current);
            if (current.ParentId is null) return chain;
            if (!byId.TryGetValue(current.ParentId.Value, out var parent)) return null;
            current = parent;
        }
    }
}

public sealed class FileLinkAuditService(CairnDbContext db, IImmutableBlobStore blobs)
{
    public const int DefaultLimit = 200;
    public const int MaxLimit = 1000;
    public const string LinkKind = "link";
    public const string MediaKind = "media";
    public const string ReasonInvalidPath = "invalid_path";
    public const string ReasonPathEscapesRoot = "path_escapes_root";
    public const string ReasonKindMismatch = "kind_mismatch";
    public const string ReasonTargetDeleted = "target_deleted";
    public const string ReasonTargetNotFound = "target_not_found";
    public const string ReasonBlobMissing = "blob_missing";

    private static readonly MarkdownPipeline MarkdownPipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions().DisableHtml().Build();

    private static readonly string[] IgnoredPrefixes =
        ["mailto:", "tel:", "data:", "javascript:", "blob:", "http://", "https://"];

    private static readonly FileLinkAuditOutcome InvalidScopeOutcome =
        new(FileLinkAuditError.InvalidScope, null);
    private static readonly FileLinkAuditOutcome InvalidLimitOutcome =
        new(FileLinkAuditError.InvalidLimit, null);
    private static readonly FileLinkAuditOutcome ScopeNotFoundOutcome =
        new(FileLinkAuditError.ScopeNotFound, null);
    private static readonly FileLinkAuditOutcome UnsupportedNodeKindOutcome =
        new(FileLinkAuditError.UnsupportedNodeKind, null);

    public static IReadOnlyList<FileLinkAuditExtractedLink> ExtractLinks(string source, FileNodeKind kind)
    {
        if (string.IsNullOrEmpty(source) || kind is not (FileNodeKind.Markdown or FileNodeKind.Html))
            return [];
        var links = new List<FileLinkAuditExtractedLink>();
        if (kind == FileNodeKind.Markdown)
        {
            var document = Markdown.Parse(source, MarkdownPipeline);
            foreach (var inline in document.Descendants<LinkInline>())
            {
                if (inline.Url is null) continue;
                links.Add(new FileLinkAuditExtractedLink(inline.Url,
                    inline.IsImage ? MediaKind : LinkKind));
            }
            return links;
        }

        var html = new HtmlParser().ParseDocument(source);
        foreach (var excluded in html.QuerySelectorAll("script, style, template, noscript").ToArray())
            excluded.Remove();
        foreach (var anchor in html.QuerySelectorAll("a[href]"))
        {
            if (anchor.GetAttribute("href") is { } href)
                links.Add(new FileLinkAuditExtractedLink(href, LinkKind));
        }
        foreach (var media in html.QuerySelectorAll("img[src], video[src], audio[src], source[src]"))
        {
            if (media.GetAttribute("src") is { } src)
                links.Add(new FileLinkAuditExtractedLink(src, MediaKind));
        }
        return links;
    }

    public static bool IsIgnoredTarget(string? rawTarget)
    {
        var value = (rawTarget ?? string.Empty).Trim();
        if (value.Length == 0 || value[0] == '#') return true;
        foreach (var prefix in IgnoredPrefixes)
        {
            if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public static bool TryParseDeepLink(string? rawTarget, out Guid workspaceId, out Guid nodeId)
    {
        workspaceId = Guid.Empty;
        nodeId = Guid.Empty;
        var path = StripQueryAndFragment((rawTarget ?? string.Empty).Trim());
        if (!path.StartsWith('/')) return false;
        var parts = path.Split('/');
        // /knowledge/{workspaceGuid}/file/{nodeGuid}
        if (parts.Length != 5 || parts[0].Length != 0) return false;
        if (!parts[1].Equals("knowledge", StringComparison.OrdinalIgnoreCase)
            || !parts[3].Equals("file", StringComparison.OrdinalIgnoreCase)) return false;
        return Guid.TryParse(parts[2], out workspaceId) && Guid.TryParse(parts[4], out nodeId);
    }

    public static string NormalizePath(IEnumerable<string> segments) =>
        string.Join('/', segments.Select(FilePath.Normalize));

    public static FileLinkAuditRelativeResult ResolveRelativePath(
        IReadOnlyList<string> documentPath, string? rawTarget)
    {
        var target = (rawTarget ?? string.Empty).Trim();
        if (IsIgnoredTarget(target)) return new FileLinkAuditRelativeResult(FileLinkAuditRelativeStatus.Ignored, null, null);
        var withoutQuery = StripQueryAndFragment(target);
        var rootRelative = withoutQuery.StartsWith('/');
        var path = rootRelative
            ? new List<string>()
            : documentPath.Take(Math.Max(0, documentPath.Count - 1)).ToList();
        var tail = rootRelative ? withoutQuery[1..] : withoutQuery;
        foreach (var raw in tail.Split('/'))
        {
            if (HasInvalidPercentEscape(raw))
                return new FileLinkAuditRelativeResult(FileLinkAuditRelativeStatus.InvalidPath, null, null);
            string part;
            try { part = Uri.UnescapeDataString(raw); }
            catch (UriFormatException)
            {
                return new FileLinkAuditRelativeResult(FileLinkAuditRelativeStatus.InvalidPath, null, null);
            }
            if (part == ".") continue;
            if (part == "..")
            {
                if (path.Count == 0)
                    return new FileLinkAuditRelativeResult(FileLinkAuditRelativeStatus.PathEscapesRoot, null, null);
                path.RemoveAt(path.Count - 1);
                continue;
            }
            if (string.IsNullOrWhiteSpace(part) || part.Contains('/') || part.Contains('\\')
                || part.Contains(':') || part.Any(char.IsControl))
                return new FileLinkAuditRelativeResult(FileLinkAuditRelativeStatus.InvalidPath, null, null);
            path.Add(part);
        }
        if (path.Count == 0 || path.Count >= FileTreeService.MaximumAncestorNodes)
            return new FileLinkAuditRelativeResult(FileLinkAuditRelativeStatus.InvalidPath, null, null);
        return new FileLinkAuditRelativeResult(FileLinkAuditRelativeStatus.Resolved,
            string.Join('/', path), path.ToArray());
    }

    public async Task<FileLinkAuditOutcome> AuditAsync(
        Guid workspaceId,
        Guid currentUserId,
        Guid? rootNodeId,
        Guid? nodeId,
        bool includeValid,
        int limit,
        CancellationToken cancellationToken)
    {
        if (rootNodeId is not null && nodeId is not null
            || rootNodeId == Guid.Empty || nodeId == Guid.Empty)
            return InvalidScopeOutcome;
        if (limit is < 1 or > MaxLimit)
            return InvalidLimitOutcome;

        // Query 1: one bulk load for the whole workspace tree (including soft-deleted rows).
        var rows = await db.FileNodes.AsNoTracking()
            .Where(item => item.WorkspaceId == workspaceId)
            .Select(item => new FileLinkAuditNode(item.Id, item.ParentId, item.Name, item.Kind,
                item.CurrentRevisionId, item.DeletedAt != null))
            .ToListAsync(cancellationToken);
        var tree = FileLinkAuditTree.Build(rows);

        string scope;
        Guid? effectiveRootNodeId;
        List<FileLinkAuditNodeInfo> targets;
        if (nodeId is { } singleId)
        {
            if (!tree.Nodes.TryGetValue(singleId, out var info) || !info.IsActive)
                return ScopeNotFoundOutcome;
            if (!info.IsDocument)
                return UnsupportedNodeKindOutcome;
            scope = "node";
            effectiveRootNodeId = singleId;
            targets = info.CurrentRevisionId is null ? [] : [info];
        }
        else if (rootNodeId is { } subtreeId)
        {
            if (!tree.Nodes.TryGetValue(subtreeId, out var info) || !info.IsActive)
                return ScopeNotFoundOutcome;
            scope = "subtree";
            effectiveRootNodeId = subtreeId;
            targets = tree.Nodes.Values
                .Where(item => item.IsActive && item.IsDocument && item.CurrentRevisionId is not null
                    && item.ChainIds is not null && item.ChainIds.Contains(subtreeId))
                .OrderBy(item => item.Path, StringComparer.Ordinal).ThenBy(item => item.Id)
                .ToList();
        }
        else
        {
            scope = "workspace";
            effectiveRootNodeId = null;
            targets = tree.Nodes.Values
                .Where(item => item.IsActive && item.IsDocument && item.CurrentRevisionId is not null)
                .OrderBy(item => item.Path, StringComparer.Ordinal).ThenBy(item => item.Id)
                .ToList();
        }

        // Query 2: one bulk load for all current revisions (including BlobKey) of scoped documents.
        var revisionIds = targets.Select(item => item.CurrentRevisionId!.Value).Distinct().ToArray();
        var revisions = revisionIds.Length == 0
            ? []
            : await db.FileRevisions.AsNoTracking()
                .Where(item => revisionIds.Contains(item.Id))
                .Select(item => new { item.Id, item.BlobKey })
                .ToDictionaryAsync(item => item.Id, item => item.BlobKey, cancellationToken);

        var unreadable = new List<FileLinkAuditUnreadableNode>();
        var broken = new List<FileLinkAuditBrokenLink>();
        var valid = new List<FileLinkAuditValidLink>();
        var pending = new List<PendingCrossLink>();
        var totalLinksChecked = 0;

        foreach (var target in targets)
        {
            if (!revisions.TryGetValue(target.CurrentRevisionId!.Value, out var blobKey))
            {
                unreadable.Add(new FileLinkAuditUnreadableNode(target.Id, target.Path, ReasonBlobMissing));
                continue;
            }
            byte[] bytes;
            try
            {
                bytes = await blobs.ReadAsync(blobKey, cancellationToken);
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                unreadable.Add(new FileLinkAuditUnreadableNode(target.Id, target.Path, ReasonBlobMissing));
                continue;
            }
            var sourcePath = target.Path.Split('/');
            foreach (var link in ExtractLinks(Encoding.UTF8.GetString(bytes), target.Kind))
            {
                var verdict = Classify(link, target, sourcePath, workspaceId, tree, pending);
                if (verdict is null) continue;
                totalLinksChecked++;
                if (verdict.IsPending) continue;
                if (verdict.Reason is not null)
                    broken.Add(new FileLinkAuditBrokenLink(target.Id, target.Path, link.LinkKind,
                        link.RawTarget, verdict.ResolvedPath, verdict.Reason));
                else
                    valid.Add(new FileLinkAuditValidLink(target.Id, target.Path, link.LinkKind,
                        link.RawTarget, verdict.TargetWorkspaceId!.Value, verdict.TargetNodeId!.Value,
                        verdict.TargetPath!));
            }
        }

        // Query 3 (only when cross-workspace deep links exist): one batch readability + target load.
        if (pending.Count > 0)
        {
            var crossWorkspaceIds = pending.Select(item => item.TargetWorkspaceId).Distinct().ToArray();
            var crossRows = await (
                from node in db.FileNodes.AsNoTracking()
                join workspace in WorkspaceAccessService.ReadableBy(db, currentUserId)
                    on node.WorkspaceId equals workspace.Id
                where crossWorkspaceIds.Contains(node.WorkspaceId)
                select new
                {
                    node.WorkspaceId,
                    Node = new FileLinkAuditNode(node.Id, node.ParentId, node.Name, node.Kind,
                        node.CurrentRevisionId, node.DeletedAt != null)
                })
                .ToListAsync(cancellationToken);
            var readableTrees = crossRows.GroupBy(item => item.WorkspaceId)
                .ToDictionary(group => group.Key,
                    group => FileLinkAuditTree.Build(group.Select(item => item.Node).ToArray()));
            foreach (var item in pending)
            {
                var match = FileLinkAuditTree.MatchDeepLink(item.TargetWorkspaceId, item.TargetNodeId,
                    workspaceId, tree, readableTrees);
                if (match.Reason is not null)
                    broken.Add(new FileLinkAuditBrokenLink(item.SourceNodeId, item.SourcePath,
                        item.LinkKind, item.RawTarget, match.ResolvedPath, match.Reason));
                else
                    valid.Add(new FileLinkAuditValidLink(item.SourceNodeId, item.SourcePath,
                        item.LinkKind, item.RawTarget, item.TargetWorkspaceId, item.TargetNodeId,
                        match.TargetPath!));
            }
        }

        var orderedBroken = broken
            .OrderBy(item => item.SourcePath, StringComparer.Ordinal)
            .ThenBy(item => item.RawTarget, StringComparer.Ordinal)
            .ThenBy(item => item.LinkKind, StringComparer.Ordinal)
            .ThenBy(item => item.SourceNodeId)
            .Take(limit)
            .ToList();
        var orderedValid = includeValid
            ? valid
                .OrderBy(item => item.SourcePath, StringComparer.Ordinal)
                .ThenBy(item => item.RawTarget, StringComparer.Ordinal)
                .ThenBy(item => item.TargetPath, StringComparer.Ordinal)
                .ThenBy(item => item.LinkKind, StringComparer.Ordinal)
                .ThenBy(item => item.SourceNodeId)
                .ThenBy(item => item.TargetNodeId)
                .Take(limit)
                .ToList()
            : [];
        var backlinks = includeValid
            ? valid.GroupBy(item => item.TargetNodeId)
                .Select(group => new FileLinkAuditBacklink(
                    group.Key,
                    group.Select(item => item.TargetPath).OrderBy(item => item, StringComparer.Ordinal).First(),
                    group.Count(),
                    group.Select(item => new FileLinkAuditBacklinkSource(item.SourceNodeId, item.SourcePath))
                        .DistinctBy(item => item.SourceNodeId)
                        .OrderBy(item => item.SourcePath, StringComparer.Ordinal)
                        .ThenBy(item => item.SourceNodeId)
                        .ToList()))
                .OrderByDescending(item => item.IncomingCount)
                .ThenBy(item => item.TargetPath, StringComparer.Ordinal)
                .ThenBy(item => item.TargetNodeId)
                .ToList()
            : [];
        var orderedUnreadable = unreadable
            .OrderBy(item => item.Path, StringComparer.Ordinal)
            .ThenBy(item => item.NodeId)
            .ToList();

        var response = new FileLinkAuditResponse(
            workspaceId,
            scope,
            effectiveRootNodeId,
            targets.Count,
            totalLinksChecked,
            valid.Count,
            broken.Count,
            broken.Count > limit,
            orderedUnreadable,
            orderedBroken,
            orderedValid,
            backlinks);
        return new FileLinkAuditOutcome(FileLinkAuditError.None, response);
    }

    private static FileLinkAuditVerdict? Classify(
        FileLinkAuditExtractedLink link,
        FileLinkAuditNodeInfo source,
        IReadOnlyList<string> sourcePath,
        Guid workspaceId,
        FileLinkAuditTree tree,
        List<PendingCrossLink> pending)
    {
        var target = link.RawTarget.Trim();
        if (IsIgnoredTarget(target)) return null;
        if (TryParseDeepLink(target, out var targetWorkspaceId, out var targetNodeId))
        {
            if (targetWorkspaceId == workspaceId)
            {
                var match = FileLinkAuditTree.MatchDeepLink(targetWorkspaceId, targetNodeId,
                    workspaceId, tree, new Dictionary<Guid, FileLinkAuditTree>());
                return match.Reason is null
                    ? FileLinkAuditVerdict.Valid(workspaceId, targetNodeId, match.TargetPath!)
                    : FileLinkAuditVerdict.Broken(match.Reason, match.ResolvedPath);
            }
            pending.Add(new PendingCrossLink(source.Id, source.Path, link.LinkKind,
                link.RawTarget, targetWorkspaceId, targetNodeId));
            return FileLinkAuditVerdict.Pending;
        }
        var relative = ResolveRelativePath(sourcePath, target);
        if (relative.Status == FileLinkAuditRelativeStatus.Ignored) return null;
        if (relative.Status == FileLinkAuditRelativeStatus.InvalidPath)
            return FileLinkAuditVerdict.Broken(ReasonInvalidPath, null);
        if (relative.Status == FileLinkAuditRelativeStatus.PathEscapesRoot)
            return FileLinkAuditVerdict.Broken(ReasonPathEscapesRoot, null);
        var resolved = tree.MatchPath(relative.Segments!, link.LinkKind);
        return resolved.Reason is null
            ? FileLinkAuditVerdict.Valid(workspaceId, resolved.TargetNodeId!.Value, resolved.TargetPath!)
            : FileLinkAuditVerdict.Broken(resolved.Reason, resolved.ResolvedPath ?? relative.ResolvedPath);
    }

    private static string StripQueryAndFragment(string value)
    {
        var cut = value.IndexOfAny(['#', '?']);
        return cut < 0 ? value : value[..cut];
    }

    private static bool HasInvalidPercentEscape(string segment)
    {
        for (var i = 0; i < segment.Length; i++)
        {
            if (segment[i] != '%') continue;
            if (i + 2 >= segment.Length || !Uri.IsHexDigit(segment[i + 1]) || !Uri.IsHexDigit(segment[i + 2]))
                return true;
            i += 2;
        }
        return false;
    }

    private sealed record PendingCrossLink(
        Guid SourceNodeId,
        string SourcePath,
        string LinkKind,
        string RawTarget,
        Guid TargetWorkspaceId,
        Guid TargetNodeId);

    private sealed record FileLinkAuditVerdict(
        string? Reason,
        string? ResolvedPath,
        Guid? TargetWorkspaceId,
        Guid? TargetNodeId,
        string? TargetPath,
        bool IsPending)
    {
        public static readonly FileLinkAuditVerdict Pending = new(null, null, null, null, null, true);
        public static FileLinkAuditVerdict Valid(Guid workspaceId, Guid nodeId, string path) =>
            new(null, null, workspaceId, nodeId, path, false);
        public static FileLinkAuditVerdict Broken(string reason, string? resolvedPath) =>
            new(reason, resolvedPath, null, null, null, false);
    }
}
