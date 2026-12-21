using System.Text.RegularExpressions;
using Cairn.Server.Data;
using Cairn.Server.Sites;
using Microsoft.EntityFrameworkCore;
using NpgsqlTypes;

namespace Cairn.Server.Indexing;

internal static class SiteSearchChunkRetrieval
{
    private const RegexOptions TokenMatchOptions = RegexOptions.IgnoreCase | RegexOptions.Singleline;
    internal const int CandidateWindow = 80;

    internal sealed record Hit(
        Guid ChunkId,
        Guid SiteId,
        Guid ReleaseId,
        string SiteTitle,
        string PagePath,
        string HeadingPath,
        string ContentText,
        string ContentSha256,
        double Score);

    internal static async Task<IReadOnlyList<Hit>> SearchAsync(
        CairnDbContext db,
        Guid actor,
        string query,
        bool exact = false,
        ISearchTokenizer? tokenizer = null,
        int limit = CandidateWindow,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query) || limit <= 0)
            return [];

        var activeTokenizer = tokenizer ?? CjkBigramSearchTokenizer.Default;
        var tsQuery = CjkBigramSearchTokenizer.ParseTsQuery(activeTokenizer, query, exactPhrase: exact);
        if (tsQuery is null)
            return [];

        var siteIds = SiteAccessService.ReadableBy(db, actor).Select(site => site.Id);
        var like = "%" + EscapeLike(query.Trim()) + "%";

        var baseRows =
            from chunk in db.SiteSearchChunks.AsNoTracking()
            join site in db.Sites.AsNoTracking() on chunk.SiteId equals site.Id
            join projection in db.SiteSearchProjections.AsNoTracking() on site.Id equals projection.SiteId
            where siteIds.Contains(site.Id)
                && site.CurrentReleaseId == chunk.ReleaseId
                && projection.TargetReleaseId == site.CurrentReleaseId
                && projection.IndexedReleaseId == site.CurrentReleaseId
                && projection.LexicalState == LexicalIndexState.Complete
                && projection.LexicalReleaseId == site.CurrentReleaseId
                && projection.LexicalPolicyVersion == SiteSearchProjection.CurrentPolicyVersion
                && projection.SecurityScannedAt != null
                && projection.SecurityRiskLevel == ContentSecurityScanner.RiskNone
            select new { chunk, site };

        if (exact)
        {
            var token = "(^|[^a-zA-Z0-9-])" + Regex.Escape(query) + "($|[^a-zA-Z0-9-])";
            var exactMatched =
                from row in baseRows
                where (row.chunk.SearchVector.Matches(tsQuery) || EF.Functions.ILike(row.site.Title, like, "\\"))
                    && (Regex.IsMatch(row.chunk.ContentText, token, TokenMatchOptions)
                        || Regex.IsMatch(row.chunk.HeadingPath, token, TokenMatchOptions)
                        || Regex.IsMatch(row.chunk.PagePath, token, TokenMatchOptions)
                        || Regex.IsMatch(row.site.Title, token, TokenMatchOptions))
                let score = (double)row.chunk.SearchVector.RankCoverDensity(tsQuery, NpgsqlTsRankingNormalization.DivideByItselfPlusOne) * 10d
                    + (Regex.IsMatch(row.site.Title, token, TokenMatchOptions) ? 2.0d : 0d)
                    + (Regex.IsMatch(row.chunk.PagePath, token, TokenMatchOptions) ? 1.5d : 0d)
                    + (Regex.IsMatch(row.chunk.HeadingPath, token, TokenMatchOptions) ? 1.5d : 0d)
                    + (Regex.IsMatch(row.chunk.ContentText, token, TokenMatchOptions) ? 1.0d : 0d)
                orderby score descending, row.chunk.PagePath, row.chunk.ChunkIndex
                select new Hit(
                    row.chunk.Id,
                    row.site.Id,
                    row.chunk.ReleaseId,
                    row.site.Title,
                    row.chunk.PagePath,
                    row.chunk.HeadingPath,
                    row.chunk.ContentText,
                    row.chunk.ContentSha256,
                    score);

            return await exactMatched.Take(Math.Min(limit, CandidateWindow)).ToListAsync(cancellationToken);
        }

        var matched =
            from row in baseRows
            where row.chunk.SearchVector.Matches(tsQuery)
            let score = (double)row.chunk.SearchVector.RankCoverDensity(tsQuery, NpgsqlTsRankingNormalization.DivideByItselfPlusOne) * 10d
                + (EF.Functions.ILike(row.site.Title, like, "\\") ? 2.0d : 0d)
                + (EF.Functions.ILike(row.chunk.PagePath, like, "\\") ? 1.5d : 0d)
                + (EF.Functions.ILike(row.chunk.HeadingPath, like, "\\") ? 1.5d : 0d)
            orderby score descending, row.chunk.PagePath, row.chunk.ChunkIndex
            select new Hit(
                row.chunk.Id,
                row.site.Id,
                row.chunk.ReleaseId,
                row.site.Title,
                row.chunk.PagePath,
                row.chunk.HeadingPath,
                row.chunk.ContentText,
                row.chunk.ContentSha256,
                score);

        return await matched.Take(Math.Min(limit, CandidateWindow)).ToListAsync(cancellationToken);
    }

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
}
