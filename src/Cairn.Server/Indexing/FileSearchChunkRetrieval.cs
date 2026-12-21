using System.Text.RegularExpressions;
using Cairn.Server.Data;
using Cairn.Server.Files;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;
using NpgsqlTypes;

namespace Cairn.Server.Indexing;

internal static class FileSearchChunkRetrieval
{
    private const RegexOptions TokenMatchOptions = RegexOptions.IgnoreCase | RegexOptions.Singleline;
    internal const int CandidateWindow = 80;

    internal sealed record Hit(Guid ChunkId, Guid WorkspaceId, Guid FileNodeId, Guid RevisionId, string Name,
        string HeadingPath, string ContentText, string ContentSha256);

    private sealed record ScoredHit(Hit Hit, double Score, int ChunkIndex);

    internal static Task<IReadOnlyList<Hit>> SearchAsync(CairnDbContext db, Guid actor,
        string query, bool exact, CancellationToken cancellationToken) =>
        SearchAsync(db, actor, query, exact, tokenizer: null, cancellationToken);

    internal static async Task<IReadOnlyList<Hit>> SearchAsync(CairnDbContext db, Guid actor,
        string query, bool exact, ISearchTokenizer? tokenizer, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        var workspaceIds = WorkspaceAccessService.ReadableBy(db, actor).Select(workspace => workspace.Id);
        var rows =
            from chunk in db.FileSearchChunks.AsNoTracking()
            join node in db.FileNodes.AsNoTracking() on chunk.FileNodeId equals node.Id
            join projection in db.FileSearchProjections.AsNoTracking() on node.Id equals projection.FileNodeId
            where workspaceIds.Contains(node.WorkspaceId)
                && node.DeletedAt == null
                && (node.Kind == FileNodeKind.Markdown || node.Kind == FileNodeKind.Html)
                && node.CurrentRevisionId == chunk.RevisionId
                && projection.TargetRevisionId == node.CurrentRevisionId
                && projection.IndexedRevisionId == node.CurrentRevisionId
                && projection.LexicalState == LexicalIndexState.Complete
                && projection.LexicalRevisionId == node.CurrentRevisionId
                && projection.LexicalPolicyVersion == DeepSeekSummaryClient.PolicyVersion
                && projection.SecurityScannedAt != null
                && projection.SecurityRiskLevel == ContentSecurityScanner.RiskNone
            select new { chunk, node };

        var activeTokenizer = tokenizer ?? CjkBigramSearchTokenizer.Default;
        var tsQuery = CjkBigramSearchTokenizer.ParseTsQuery(activeTokenizer, query, exactPhrase: exact);
        var trimmed = query.Trim();
        var like = "%" + EscapeLike(trimmed) + "%";

        if (exact)
        {
            var token = "(^|[^a-zA-Z0-9-])" + Regex.Escape(query) + "($|[^a-zA-Z0-9-])";
            List<ScoredHit> tokenizedExact = [];
            if (tsQuery is not null)
            {
                tokenizedExact = await rows.Where(row =>
                        row.chunk.TokenizedVector != null
                        && (row.chunk.TokenizedVector.Matches(tsQuery)
                            || EF.Functions.ILike(row.node.Name, like, "\\"))
                        && (Regex.IsMatch(row.chunk.ContentText, token, TokenMatchOptions)
                            || Regex.IsMatch(row.chunk.HeadingPath, token, TokenMatchOptions)
                            || Regex.IsMatch(row.node.Name, token, TokenMatchOptions)))
                    .Select(row => new
                    {
                        row.chunk.Id,
                        row.node.WorkspaceId,
                        NodeId = row.node.Id,
                        row.chunk.RevisionId,
                        row.node.Name,
                        row.chunk.HeadingPath,
                        row.chunk.ContentText,
                        row.chunk.ContentSha256,
                        row.chunk.ChunkIndex,
                        Score = (double)row.chunk.TokenizedVector!.RankCoverDensity(tsQuery, NpgsqlTsRankingNormalization.DivideByItselfPlusOne) * 10d
                            + (Regex.IsMatch(row.node.Name, token, TokenMatchOptions) ? 2.0d : 0d)
                            + (Regex.IsMatch(row.chunk.HeadingPath, token, TokenMatchOptions) ? 1.5d : 0d)
                            + (Regex.IsMatch(row.chunk.ContentText, token, TokenMatchOptions) ? 1.0d : 0d)
                    })
                    .OrderByDescending(row => row.Score)
                    .ThenBy(row => row.ChunkIndex)
                    .Take(CandidateWindow)
                    .Select(row => new ScoredHit(
                        new Hit(row.Id, row.WorkspaceId, row.NodeId, row.RevisionId, row.Name,
                            row.HeadingPath, row.ContentText, row.ContentSha256),
                        row.Score,
                        row.ChunkIndex))
                    .ToListAsync(cancellationToken);
            }

            List<ScoredHit> legacyExact = [];
            if (tokenizedExact.Count < CandidateWindow)
            {
                legacyExact = await rows.Where(row =>
                        row.chunk.TokenizedVector == null
                        && (Regex.IsMatch(row.chunk.ContentText, token, TokenMatchOptions)
                            || Regex.IsMatch(row.chunk.HeadingPath, token, TokenMatchOptions)
                            || Regex.IsMatch(row.node.Name, token, TokenMatchOptions)))
                    .Select(row => new
                    {
                        row.chunk.Id,
                        row.node.WorkspaceId,
                        NodeId = row.node.Id,
                        row.chunk.RevisionId,
                        row.node.Name,
                        row.chunk.HeadingPath,
                        row.chunk.ContentText,
                        row.chunk.ContentSha256,
                        row.chunk.ChunkIndex,
                        Score = (Regex.IsMatch(row.node.Name, token, TokenMatchOptions) ? 1.5d : 0d)
                            + (Regex.IsMatch(row.chunk.HeadingPath, token, TokenMatchOptions) ? 1.5d : 0d)
                            + (Regex.IsMatch(row.chunk.ContentText, token, TokenMatchOptions) ? 1.0d : 0d)
                    })
                    .OrderByDescending(row => row.Score)
                    .ThenBy(row => row.ChunkIndex)
                    .Take(CandidateWindow)
                    .Select(row => new ScoredHit(
                        new Hit(row.Id, row.WorkspaceId, row.NodeId, row.RevisionId, row.Name,
                            row.HeadingPath, row.ContentText, row.ContentSha256),
                        row.Score,
                        row.ChunkIndex))
                    .ToListAsync(cancellationToken);
            }

            return MergeHits(tokenizedExact, legacyExact);
        }

        List<ScoredHit> tokenizedHits = [];
        if (tsQuery is not null)
        {
            tokenizedHits = await rows.Where(row =>
                    row.chunk.TokenizedVector != null
                    && row.chunk.TokenizedVector.Matches(tsQuery))
                .Select(row => new
                {
                    row.chunk.Id,
                    row.node.WorkspaceId,
                    NodeId = row.node.Id,
                    row.chunk.RevisionId,
                    row.node.Name,
                    row.chunk.HeadingPath,
                    row.chunk.ContentText,
                    row.chunk.ContentSha256,
                    row.chunk.ChunkIndex,
                    Score = (double)row.chunk.TokenizedVector!.RankCoverDensity(tsQuery, NpgsqlTsRankingNormalization.DivideByItselfPlusOne) * 10d
                        + (EF.Functions.ILike(row.node.Name, like, "\\") ? 2.0d : 0d)
                        + (EF.Functions.ILike(row.chunk.HeadingPath, like, "\\") ? 1.5d : 0d)
                        + (EF.Functions.ILike(row.chunk.ContentText, like, "\\") ? 0.5d : 0d)
                })
                .OrderByDescending(row => row.Score)
                .ThenBy(row => row.ChunkIndex)
                .Take(CandidateWindow)
                .Select(row => new ScoredHit(
                    new Hit(row.Id, row.WorkspaceId, row.NodeId, row.RevisionId, row.Name,
                        row.HeadingPath, row.ContentText, row.ContentSha256),
                    row.Score,
                    row.ChunkIndex))
                .ToListAsync(cancellationToken);
        }

        // Transition safety net (DEC-07): fall back to legacy 'simple' + trgm only for rows not yet tokenized.
        List<ScoredHit> legacyHits = [];
        if (tokenizedHits.Count < CandidateWindow)
        {
            legacyHits = await rows.Where(row =>
                    row.chunk.TokenizedVector == null
                    && (row.chunk.SearchVector.Matches(EF.Functions.PlainToTsQuery("simple", query))
                        || EF.Functions.ILike(row.chunk.ContentText, like, "\\")
                        || EF.Functions.ILike(row.chunk.HeadingPath, like, "\\")
                        || EF.Functions.ILike(row.node.Name, like, "\\")))
                .Select(row => new
                {
                    row.chunk.Id,
                    row.node.WorkspaceId,
                    NodeId = row.node.Id,
                    row.chunk.RevisionId,
                    row.node.Name,
                    row.chunk.HeadingPath,
                    row.chunk.ContentText,
                    row.chunk.ContentSha256,
                    row.chunk.ChunkIndex,
                    Score = (double)row.chunk.SearchVector.RankCoverDensity(EF.Functions.PlainToTsQuery("simple", query)) * 10d
                        + (double)EF.Functions.Greatest(
                            EF.Functions.TrigramsSimilarity(row.chunk.ContentText, query),
                            EF.Functions.TrigramsWordSimilarity(query, row.chunk.ContentText))
                        + (double)EF.Functions.TrigramsSimilarity(row.chunk.HeadingPath, query) * 1.5d
                        + (double)EF.Functions.TrigramsSimilarity(row.node.Name, query) * 1.5d
                        + (EF.Functions.ILike(row.chunk.ContentText, like, "\\") ? 1d : 0d)
                        + (EF.Functions.ILike(row.chunk.HeadingPath, like, "\\") ? 1.5d : 0d)
                        + (EF.Functions.ILike(row.node.Name, like, "\\") ? 1.5d : 0d)
                })
                .OrderByDescending(row => row.Score)
                .ThenBy(row => row.ChunkIndex)
                .Take(CandidateWindow)
                .Select(row => new ScoredHit(
                    new Hit(row.Id, row.WorkspaceId, row.NodeId, row.RevisionId, row.Name,
                        row.HeadingPath, row.ContentText, row.ContentSha256),
                    row.Score,
                    row.ChunkIndex))
                .ToListAsync(cancellationToken);
        }

        var merged = MergeHits(tokenizedHits, legacyHits);
        if (merged.Count > 0)
            return merged;

        // Filename-only fallback when no chunk body/heading matched (e.g., searching by document title).
        return await rows.Where(row => EF.Functions.ILike(row.node.Name, like, "\\"))
            .OrderByDescending(row => EF.Functions.TrigramsSimilarity(row.node.Name, query))
            .ThenBy(row => row.chunk.ChunkIndex)
            .Take(CandidateWindow)
            .Select(row => new Hit(row.chunk.Id, row.node.WorkspaceId, row.node.Id, row.chunk.RevisionId, row.node.Name,
                row.chunk.HeadingPath, row.chunk.ContentText, row.chunk.ContentSha256))
            .ToListAsync(cancellationToken);
    }

    private static IReadOnlyList<Hit> MergeHits(List<ScoredHit> primary, List<ScoredHit> fallback)
    {
        if (fallback.Count == 0)
            return primary.Select(item => item.Hit).ToList();
        if (primary.Count == 0)
            return fallback.Select(item => item.Hit).ToList();

        var seen = new HashSet<Guid>(primary.Count + fallback.Count);
        var combined = new List<ScoredHit>(primary.Count + fallback.Count);
        foreach (var item in primary)
        {
            if (seen.Add(item.Hit.ChunkId))
                combined.Add(item);
        }
        foreach (var item in fallback)
        {
            if (seen.Add(item.Hit.ChunkId))
                combined.Add(item);
        }
        return combined
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.ChunkIndex)
            .Take(CandidateWindow)
            .Select(item => item.Hit)
            .ToList();
    }

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
}
