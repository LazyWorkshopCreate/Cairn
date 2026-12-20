using System.Text.RegularExpressions;
using Cairn.Server.Data;
using Cairn.Server.Files;
using Cairn.Server.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Indexing;

internal static class FileSearchChunkRetrieval
{
    private const RegexOptions TokenMatchOptions = RegexOptions.IgnoreCase | RegexOptions.Singleline;
    internal const int CandidateWindow = 80;

    internal sealed record Hit(Guid ChunkId, Guid WorkspaceId, Guid FileNodeId, Guid RevisionId, string Name,
        string HeadingPath, string ContentText, string ContentSha256);

    internal static async Task<IReadOnlyList<Hit>> SearchAsync(CairnDbContext db, Guid actor,
        string query, bool exact, CancellationToken cancellationToken)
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
                && projection.State == FileIndexState.Complete
                && projection.SecurityScannedAt != null
                && projection.SecurityRiskLevel == ContentSecurityScanner.RiskNone
                && projection.PolicyVersion == DeepSeekSummaryClient.PolicyVersion
            select new { chunk, node };

        if (exact)
        {
            var token = "(^|[^a-zA-Z0-9-])" + Regex.Escape(query) + "($|[^a-zA-Z0-9-])";
            return await rows.Where(row =>
                    Regex.IsMatch(row.chunk.ContentText, token, TokenMatchOptions)
                    || Regex.IsMatch(row.chunk.HeadingPath, token, TokenMatchOptions)
                    || Regex.IsMatch(row.node.Name, token, TokenMatchOptions))
                .OrderByDescending(row =>
                    (Regex.IsMatch(row.node.Name, token, TokenMatchOptions) ? 1.5d : 0d)
                    + (Regex.IsMatch(row.chunk.HeadingPath, token, TokenMatchOptions) ? 1.5d : 0d)
                    + (Regex.IsMatch(row.chunk.ContentText, token, TokenMatchOptions) ? 1d : 0d))
                .ThenBy(row => row.chunk.ChunkIndex)
                .Take(CandidateWindow)
                .Select(row => new Hit(row.chunk.Id, row.node.WorkspaceId, row.node.Id, row.chunk.RevisionId, row.node.Name,
                    row.chunk.HeadingPath, row.chunk.ContentText, row.chunk.ContentSha256))
                .ToListAsync(cancellationToken);
        }

        var like = "%" + query.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";
        return await rows.Where(row =>
                row.chunk.SearchVector.Matches(EF.Functions.PlainToTsQuery("simple", query))
                || EF.Functions.ILike(row.chunk.ContentText, like, "\\")
                || EF.Functions.ILike(row.chunk.HeadingPath, like, "\\")
                || EF.Functions.ILike(row.node.Name, like, "\\")
                || EF.Functions.TrigramsAreWordSimilar(query, row.chunk.ContentText)
                || EF.Functions.TrigramsAreSimilar(row.chunk.HeadingPath, query)
                || EF.Functions.TrigramsAreSimilar(row.node.Name, query))
            .OrderByDescending(row =>
                (double)row.chunk.SearchVector.RankCoverDensity(EF.Functions.PlainToTsQuery("simple", query)) * 10d
                + (double)EF.Functions.Greatest(
                    EF.Functions.TrigramsSimilarity(row.chunk.ContentText, query),
                    EF.Functions.TrigramsWordSimilarity(query, row.chunk.ContentText))
                + (double)EF.Functions.TrigramsSimilarity(row.chunk.HeadingPath, query) * 1.5d
                + (double)EF.Functions.TrigramsSimilarity(row.node.Name, query) * 1.5d
                + (EF.Functions.ILike(row.chunk.ContentText, like, "\\") ? 1d : 0d)
                + (EF.Functions.ILike(row.chunk.HeadingPath, like, "\\") ? 1.5d : 0d)
                + (EF.Functions.ILike(row.node.Name, like, "\\") ? 1.5d : 0d))
            .ThenBy(row => row.chunk.ChunkIndex)
            .Take(CandidateWindow)
            .Select(row => new Hit(row.chunk.Id, row.node.WorkspaceId, row.node.Id, row.chunk.RevisionId, row.node.Name,
                row.chunk.HeadingPath, row.chunk.ContentText, row.chunk.ContentSha256))
            .ToListAsync(cancellationToken);
    }
}
