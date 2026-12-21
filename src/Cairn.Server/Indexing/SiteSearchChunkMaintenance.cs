using System.Security.Cryptography;
using System.Text;
using Cairn.Server.Data;
using Microsoft.EntityFrameworkCore;
using NpgsqlTypes;

namespace Cairn.Server.Indexing;

internal static class SiteSearchChunkMaintenance
{
    internal const int MaxPagePathChars = 500;
    internal const int MaxPathAndHeadingTokens = 384;
    internal const int MaxContentTokens = 3712;

    internal sealed record SitePageChunk(
        string PagePath,
        int ChunkIndex,
        string HeadingPath,
        string ContentText,
        string ContentSha256,
        int ByteLength);

    internal readonly record struct SiteChunkSyncStats(
        int Total,
        int Inserted,
        int Updated,
        int Deleted,
        int Unchanged,
        int RecycledOtherReleases);

    private sealed record ExistingSiteChunk(Guid Id, string PagePath, int ChunkIndex, string ContentSha256);

    internal static string Hash(string pagePath, string headingPath, string contentText) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(pagePath + "\n" + headingPath + "\n" + contentText)))
            .ToLowerInvariant();

    internal static NpgsqlTsVector BuildChunkVector(
        ISearchTokenizer tokenizer,
        string pagePath,
        string headingPath,
        string contentText)
    {
        var pathAndHeading = string.IsNullOrEmpty(headingPath)
            ? pagePath
            : pagePath + " " + headingPath;
        return CjkBigramSearchTokenizer.BuildWeightedTsVector(
            tokenizer,
            ('B', pathAndHeading, MaxPathAndHeadingTokens),
            ('D', contentText, MaxContentTokens));
    }

    internal static async Task<SiteChunkSyncStats> ReplaceReleaseAsync(
        CairnDbContext db,
        Guid siteId,
        Guid releaseId,
        IReadOnlyList<SitePageChunk> chunks,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        ISearchTokenizer? tokenizer = null)
    {
        var recycled = await DeleteOtherReleasesAsync(db, siteId, releaseId, cancellationToken);

        if (chunks.Count == 0)
        {
            var deletedAll = await DeleteReleaseAsync(db, siteId, releaseId, cancellationToken);
            return new SiteChunkSyncStats(0, 0, 0, deletedAll, 0, recycled);
        }

        var activeTokenizer = tokenizer ?? CjkBigramSearchTokenizer.Default;
        var existing = await db.SiteSearchChunks.AsNoTracking()
            .Where(row => row.SiteId == siteId && row.ReleaseId == releaseId)
            .Select(row => new ExistingSiteChunk(row.Id, row.PagePath, row.ChunkIndex, row.ContentSha256))
            .ToListAsync(cancellationToken);

        var byKey = new Dictionary<(string PagePath, string Hash), List<ExistingSiteChunk>>();
        foreach (var row in existing)
        {
            var key = (row.PagePath, row.ContentSha256.Trim().ToLowerInvariant());
            if (!byKey.TryGetValue(key, out var list))
            {
                list = [];
                byKey[key] = list;
            }
            list.Add(row);
        }

        var matchedIds = new HashSet<Guid>();
        var unchanged = 0;
        var shifted = new List<(ExistingSiteChunk Existing, SitePageChunk Incoming)>();
        var toInsert = new List<SitePageChunk>();
        var unmatched = new List<SitePageChunk>();

        foreach (var chunk in chunks)
        {
            var match = TakeMatch(byKey, chunk.PagePath, chunk.ContentSha256, chunk.ChunkIndex, exactIndexOnly: true);
            if (match is null)
            {
                unmatched.Add(chunk);
                continue;
            }
            matchedIds.Add(match.Id);
            unchanged++;
        }

        foreach (var chunk in unmatched)
        {
            var match = TakeMatch(byKey, chunk.PagePath, chunk.ContentSha256, chunk.ChunkIndex, exactIndexOnly: false);
            if (match is null)
            {
                toInsert.Add(chunk);
                continue;
            }
            matchedIds.Add(match.Id);
            shifted.Add((match, chunk));
        }

        var toDeleteIds = existing
            .Where(row => !matchedIds.Contains(row.Id))
            .Select(row => row.Id)
            .ToList();

        var occupied = existing
            .Where(row => matchedIds.Contains(row.Id))
            .Select(row => (row.PagePath, row.ChunkIndex))
            .ToHashSet();

        var safeUpdates = new List<(ExistingSiteChunk Existing, SitePageChunk Incoming)>(shifted.Count);
        foreach (var item in shifted)
        {
            var target = (item.Incoming.PagePath, item.Incoming.ChunkIndex);
            if (occupied.Contains(target))
            {
                toDeleteIds.Add(item.Existing.Id);
                toInsert.Add(item.Incoming);
            }
            else
            {
                occupied.Remove((item.Existing.PagePath, item.Existing.ChunkIndex));
                occupied.Add(target);
                safeUpdates.Add(item);
            }
        }

        var deleted = 0;
        if (toDeleteIds.Count > 0)
        {
            deleted = await db.SiteSearchChunks
                .Where(row => toDeleteIds.Contains(row.Id))
                .ExecuteDeleteAsync(cancellationToken);
        }

        var updated = 0;
        foreach (var (oldRow, incoming) in safeUpdates)
        {
            updated += await db.SiteSearchChunks
                .Where(row => row.Id == oldRow.Id)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.ChunkIndex, incoming.ChunkIndex)
                    .SetProperty(row => row.UpdatedAt, now), cancellationToken);
        }

        if (toInsert.Count > 0)
        {
            db.SiteSearchChunks.AddRange(toInsert.Select(chunk => new SiteSearchChunk
            {
                Id = Guid.NewGuid(),
                SiteId = siteId,
                ReleaseId = releaseId,
                PagePath = chunk.PagePath,
                ChunkIndex = chunk.ChunkIndex,
                HeadingPath = chunk.HeadingPath,
                ContentText = chunk.ContentText,
                ContentSha256 = chunk.ContentSha256,
                ByteLength = chunk.ByteLength,
                SearchVector = BuildChunkVector(activeTokenizer, chunk.PagePath, chunk.HeadingPath, chunk.ContentText),
                UpdatedAt = now
            }));
            await db.SaveChangesAsync(cancellationToken);
        }

        return new SiteChunkSyncStats(chunks.Count, toInsert.Count, updated, deleted, unchanged, recycled);
    }

    internal static Task<int> DeleteOtherReleasesAsync(
        CairnDbContext db, Guid siteId, Guid keepReleaseId, CancellationToken cancellationToken) =>
        db.SiteSearchChunks
            .Where(row => row.SiteId == siteId && row.ReleaseId != keepReleaseId)
            .ExecuteDeleteAsync(cancellationToken);

    internal static Task<int> DeleteReleaseAsync(
        CairnDbContext db, Guid siteId, Guid releaseId, CancellationToken cancellationToken) =>
        db.SiteSearchChunks
            .Where(row => row.SiteId == siteId && row.ReleaseId == releaseId)
            .ExecuteDeleteAsync(cancellationToken);

    internal static Task<int> DeleteSiteAsync(
        CairnDbContext db, Guid siteId, CancellationToken cancellationToken) =>
        db.SiteSearchChunks
            .Where(row => row.SiteId == siteId)
            .ExecuteDeleteAsync(cancellationToken);

    private static ExistingSiteChunk? TakeMatch(
        Dictionary<(string PagePath, string Hash), List<ExistingSiteChunk>> byKey,
        string pagePath,
        string hash,
        int targetIndex,
        bool exactIndexOnly)
    {
        if (!byKey.TryGetValue((pagePath, hash.Trim().ToLowerInvariant()), out var list) || list.Count == 0)
            return null;

        var pick = -1;
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i].ChunkIndex == targetIndex)
            {
                pick = i;
                break;
            }
        }

        if (pick < 0)
        {
            if (exactIndexOnly)
                return null;
            pick = 0;
        }

        var selected = list[pick];
        list.RemoveAt(pick);
        return selected;
    }
}
