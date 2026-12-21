using Cairn.Server.Data;
using Cairn.Server.Files;
using Cairn.Server.Sites;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Indexing;

internal static class CairnSearch
{
    internal static Task<SearchResultPayload> SearchAsync(CairnDbContext db, Guid userId,
        string? q, string? tag, string? type, CancellationToken cancellationToken) =>
        SearchAsync(db, userId, q, tag, type, tokenizer: null, cancellationToken);

    internal static async Task<SearchResultPayload> SearchAsync(CairnDbContext db, Guid userId,
        string? q, string? tag, string? type, ISearchTokenizer? tokenizer, CancellationToken cancellationToken)
    {
        var visibleWorkspaces = WorkspaceAccessService.ReadableBy(db, userId);
        var visibleIds = visibleWorkspaces.Select(x => x.Id);
        var visibleSites = SiteAccessService.ReadableBy(db, userId);
        var chunkIds = q is null || type is "workspace" or "site" or "image" or "asset" ? [] : (await FileSearchChunkRetrieval.SearchAsync(db, userId, q,
            exact: false, tokenizer, cancellationToken)).Select(item => item.FileNodeId).Distinct().ToArray();
        var pattern = q is null ? null : "%" + q.Replace("\\", "\\\\").Replace("%", "\\%")
            .Replace("_", "\\_") + "%";
        var results = new List<SearchHit>();

        if (type is null or "workspace")
        {
            var matchingWorkspaces = visibleWorkspaces;
            if (pattern is not null)
                matchingWorkspaces = matchingWorkspaces.Where(x => EF.Functions.ILike(x.Name, pattern, "\\")
                    || EF.Functions.ILike(x.Description, pattern, "\\") || x.Tags.Contains(q!));
            if (tag is not null) matchingWorkspaces = matchingWorkspaces.Where(x => x.Tags.Contains(tag));
            var workspaces = await matchingWorkspaces.OrderBy(x => x.Name).Take(50)
                .ToListAsync(cancellationToken);
            results.AddRange(workspaces.Select(x => new SearchHit("workspace", x.Id, null, null, null,
                x.Name, x.Description, x.Tags, [], null)));
        }

        var riskTag = ContentSecurityScanner.IsHighRiskTag(tag);
        if (type is null or "site" && results.Count < 50)
        {
            var sites = from site in visibleSites
                        join index in db.SiteSearchProjections.AsNoTracking().WithMetadataEligibility()
                            on site.Id equals index.Projection.SiteId into projections
                        from index in projections.DefaultIfEmpty()
                        select new
                        {
                            Site = site, index.Projection,
                            HasGeneratedMetadata = index.Projection != null && index.Projection.TargetReleaseId == site.CurrentReleaseId
                                && index.IsSafe
                        };
            if (pattern is not null)
                sites = sites.Where(x => EF.Functions.ILike(x.Site.Title, pattern, "\\")
                    || EF.Functions.ILike(x.Site.Description, pattern, "\\")
                    || x.Site.Tags.Contains(q!)
                    || x.Projection != null && x.Projection.IndexedReleaseId == x.Site.CurrentReleaseId
                        && x.Projection.ExtractedText != null && x.Projection.SecurityScannedAt != null
                        && x.Projection.LexicalState == LexicalIndexState.Complete
                        && x.Projection.LexicalReleaseId == x.Site.CurrentReleaseId
                        && x.Projection.LexicalPolicyVersion == SiteSearchProjection.CurrentPolicyVersion
                        && x.Projection.SecurityRiskLevel == ContentSecurityScanner.RiskNone
                        && (EF.Functions.ILike(x.Projection.ExtractedText, pattern, "\\")
                            || EF.Functions.ToTsVector("simple", x.Projection.ExtractedText)
                                .Matches(EF.Functions.PlainToTsQuery("simple", q!)))
                    || x.Projection != null && x.HasGeneratedMetadata
                        && (x.Projection.Tags.Contains(q!) || x.Projection.Summary != null
                            && EF.Functions.ILike(x.Projection.Summary, pattern, "\\")));
            if (tag is not null)
                sites = sites.Where(x => x.Site.Tags.Contains(tag)
                    || x.Projection != null
                        && (x.HasGeneratedMetadata
                            || (riskTag && x.Projection.TargetReleaseId == x.Site.CurrentReleaseId
                                && x.Projection.SecurityRiskLevel == ContentSecurityScanner.RiskHigh))
                        && x.Projection.Tags.Contains(tag));
            var matches = await sites.OrderBy(x => x.Site.Title).Take(50 - results.Count)
                .ToListAsync(cancellationToken);
            results.AddRange(matches.Select(x =>
            {
                var generated = x.HasGeneratedMetadata;
                var riskLevel = x.Projection is not null && x.Projection.TargetReleaseId == x.Site.CurrentReleaseId
                    ? x.Projection.SecurityRiskLevel
                    : ContentSecurityScanner.RiskNone;
                return new SearchHit("site", null, x.Site.Id, null, null, x.Site.Title,
                    x.Site.Description, x.Site.Tags, IndexMetadata.VisibleTags(x.Projection?.Tags, generated, riskLevel == ContentSecurityScanner.RiskHigh),
                    generated ? x.Projection!.Summary : null, riskLevel);
            }));
        }

        if (type is null or "markdown" or "html" or "image" or "asset" && results.Count < 50)
        {
            var files = from node in db.FileNodes.AsNoTracking()
                        join index in db.FileSearchProjections.AsNoTracking().WithMetadataEligibility()
                            on node.Id equals index.Projection.FileNodeId into projections
                        from index in projections.DefaultIfEmpty()
                        where visibleIds.Contains(node.WorkspaceId) && node.DeletedAt == null
                            && node.Kind != FileNodeKind.Folder
                        select new
                        {
                            Node = node, index.Projection,
                            HasGeneratedMetadata = index.Projection != null && index.Projection.TargetRevisionId == node.CurrentRevisionId
                                && index.IsSafe
                        };
            if (type is not null)
            {
                var kind = type switch
                {
                    "markdown" => FileNodeKind.Markdown,
                    "html" => FileNodeKind.Html,
                    "asset" => FileNodeKind.Asset,
                    _ => FileNodeKind.Image
                };
                files = files.Where(x => x.Node.Kind == kind);
            }
            if (pattern is not null)
                files = files.Where(x => EF.Functions.ILike(x.Node.Name, pattern, "\\")
                    || EF.Functions.ILike(x.Node.Description, pattern, "\\")
                    || x.Node.Tags.Contains(q!)
                    || chunkIds.Contains(x.Node.Id)
                    || EF.Functions.TrigramsAreSimilar(x.Node.Name, q!)
                    || x.Projection != null && x.Projection.IndexedRevisionId == x.Node.CurrentRevisionId
                        && x.Projection.ExtractedText != null && x.Projection.SecurityScannedAt != null
                        && x.Projection.LexicalState == LexicalIndexState.Complete
                        && x.Projection.LexicalRevisionId == x.Node.CurrentRevisionId
                        && x.Projection.LexicalPolicyVersion == DeepSeekSummaryClient.PolicyVersion
                        && x.Projection.SecurityRiskLevel == ContentSecurityScanner.RiskNone
                        && (EF.Functions.ILike(x.Projection.ExtractedText, pattern, "\\")
                            || EF.Functions.ToTsVector("simple", x.Projection.ExtractedText)
                                .Matches(EF.Functions.PlainToTsQuery("simple", q!)))
                    || x.Projection != null && x.HasGeneratedMetadata
                        && (x.Projection.Tags.Contains(q!) || x.Projection.Summary != null
                            && EF.Functions.ILike(x.Projection.Summary, pattern, "\\")));
            if (tag is not null)
                files = files.Where(x => x.Node.Tags.Contains(tag)
                    || x.Projection != null
                        && (x.HasGeneratedMetadata
                            || (riskTag && x.Projection.TargetRevisionId == x.Node.CurrentRevisionId
                                && x.Projection.SecurityRiskLevel == ContentSecurityScanner.RiskHigh))
                        && x.Projection.Tags.Contains(tag));
            var matches = await files.OrderBy(x => x.Node.Name).Take(50 - results.Count)
                .ToListAsync(cancellationToken);
            var paths = await BuildPathsAsync(db, matches.Select(x => x.Node).ToArray(), cancellationToken);
            results.AddRange(matches
                .Where(x => paths.ContainsKey(x.Node.Id))
                .Select(x =>
                {
                    var generated = x.HasGeneratedMetadata;
                    var riskLevel = x.Projection is not null && x.Projection.TargetRevisionId == x.Node.CurrentRevisionId
                        ? x.Projection.SecurityRiskLevel
                        : ContentSecurityScanner.RiskNone;
                    return new SearchHit(x.Node.Kind.ToString().ToLowerInvariant(), x.Node.WorkspaceId,
                        null, x.Node.Id, paths[x.Node.Id], x.Node.Name, x.Node.Description,
                        x.Node.Tags, IndexMetadata.VisibleTags(x.Projection?.Tags, generated, riskLevel == ContentSecurityScanner.RiskHigh),
                        generated ? x.Projection!.Summary : null, riskLevel);
                }));
        }
        return new SearchResultPayload(results, results.Count);
    }

    private static async Task<Dictionary<Guid, string>> BuildPathsAsync(CairnDbContext db, FileNode[] matches,
        CancellationToken cancellationToken)
    {
        var nodes = matches.ToDictionary(x => x.Id);
        var pending = matches.Where(x => x.ParentId is not null).Select(x => x.ParentId!.Value).ToHashSet();
        for (var depth = 0; pending.Count > 0 && depth < 64; depth++)
        {
            pending.ExceptWith(nodes.Keys);
            if (pending.Count == 0) break;
            var parents = await db.FileNodes.AsNoTracking().Where(x => pending.Contains(x.Id)).ToListAsync(cancellationToken);
            pending.Clear();
            foreach (var parent in parents)
            {
                nodes[parent.Id] = parent;
                if (parent.ParentId is Guid parentId) pending.Add(parentId);
            }
        }

        var paths = new Dictionary<Guid, string>();
        foreach (var match in matches)
        {
            var segments = new List<string>();
            var node = match;
            var active = match.DeletedAt is null;
            for (var depth = 0; active && node.ParentId is not null && depth < 64; depth++)
            {
                segments.Add(node.Name);
                if (!nodes.TryGetValue(node.ParentId.Value, out var parent)
                    || parent.WorkspaceId != match.WorkspaceId || parent.DeletedAt is not null)
                {
                    active = false;
                }
                else
                {
                    node = parent;
                }
            }
            if (!active || node.ParentId is not null || node.DeletedAt is not null) continue;
            segments.Reverse();
            paths[match.Id] = string.Join('/', segments);
        }
        return paths;
    }
}

public sealed record SearchHit(
    string Type,
    Guid? WorkspaceId,
    Guid? SiteId,
    Guid? FileNodeId,
    string? Path,
    string Name,
    string Description,
    string[] HumanTags,
    string[] GeneratedTags,
    string? Summary,
    string SecurityRiskLevel = ContentSecurityScanner.RiskNone)
{
    public double? Score { get; init; }
    public string? Snippet { get; init; }
    public string[] HighlightTerms { get; init; } = [];
    public string? PagePath { get; init; }
    public string? HeadingPath { get; init; }
    public string? Status { get; init; }
    public Guid? ProjectId { get; init; }
    public Guid? RequirementId { get; init; }
    public Guid? TaskId { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
}

public sealed record SearchResultPayload(
    IReadOnlyList<SearchHit> Results,
    int TotalReturned,
    string? NextCursor = null,
    bool HasMore = false);
