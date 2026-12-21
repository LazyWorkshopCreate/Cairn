using System.Globalization;
using System.Text;
using Cairn.Server.Data;
using Cairn.Server.Files;
using Cairn.Server.Projects;
using Cairn.Server.Sites;
using Cairn.Server.Tasks;
using Cairn.Server.Workspaces;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Cairn.Server.Indexing;

public sealed record UnifiedSearchRequest(
    Guid ActorUserId,
    string? Query = null,
    string? Tag = null,
    string? Type = null,
    string? Cursor = null,
    int Limit = UnifiedSearchService.DefaultLimit,
    bool IncludeSnippets = true,
    Guid? WorkspaceId = null);

public sealed record UnifiedSearchResult(
    IReadOnlyList<SearchHit> Results,
    string? NextCursor,
    bool HasMore)
{
    public int TotalReturned => Results.Count;

    public SearchResultPayload ToPayload() => new(Results, Results.Count, NextCursor, HasMore);
}

/// <summary>
/// Single-owner unified search engine over <c>search_documents</c>, <c>file_search_chunks</c>,
/// and <c>site_search_chunks</c>. Uses a two-stage design:
/// Stage 1 pre-resolves <c>LocalOwner</c> visible workspaces, non-archived projects, and sites;
/// Stage 2 runs an independently GIN-indexable <c>matched_ids UNION</c> CTE with live entity,
/// current revision/release, security/policy, and tag gating, DB-side scoring, and 5-part keyset
/// cursor pagination pinned to <c>SnapshotNow</c>.
/// </summary>
public sealed class UnifiedSearchService(
    CairnDbContext db,
    ProjectAccessService projectAccess,
    ISearchTokenizer tokenizer,
    TimeProvider clock)
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 50;
    public const int MaxQueryLength = 100;
    public const int MaxTagLength = 40;
    public const int DefaultSnippetLength = 220;
    public const int MaxResolvedPathLength = 2048;

    internal readonly record struct SearchCursor(
        double Score,
        DateTimeOffset UpdatedAt,
        Guid Id,
        DateTimeOffset SnapshotNow);

    public static string? NormalizeTypeFilter(string? type)
    {
        if (string.IsNullOrWhiteSpace(type))
            return null;
        return type.Trim().ToLowerInvariant();
    }

    public static bool IsValidTypeFilter(string? type)
    {
        var normalized = NormalizeTypeFilter(type);
        return normalized is null or "workspace" or "project" or "requirement" or "task"
            or "document" or "markdown" or "html" or "image" or "asset" or "site";
    }

    internal static double RoundScore(double score) =>
        Math.Round(score, 6, MidpointRounding.AwayFromZero);

    internal static string EncodeCursor(double score, DateTimeOffset updatedAt, Guid id, DateTimeOffset snapshotNow)
    {
        var rounded = RoundScore(score);
        var payload = string.Create(
            CultureInfo.InvariantCulture,
            $"v1|{rounded:R}|{updatedAt.ToUniversalTime().Ticks}|{id:N}|{snapshotNow.ToUniversalTime().Ticks}");
        return WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(payload));
    }

    internal static bool TryDecodeCursor(string? cursor, out SearchCursor parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(cursor))
            return false;
        try
        {
            var raw = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(cursor.Trim()));
            var parts = raw.Split('|');
            if (parts.Length != 5 || parts[0] != "v1")
                return false;
            if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var score)
                || double.IsNaN(score) || double.IsInfinity(score))
                return false;
            if (!long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks)
                || ticks < DateTimeOffset.MinValue.Ticks || ticks > DateTimeOffset.MaxValue.Ticks)
                return false;
            if (!Guid.TryParseExact(parts[3], "N", out var id))
                return false;
            if (!long.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var nowTicks)
                || nowTicks < DateTimeOffset.MinValue.Ticks || nowTicks > DateTimeOffset.MaxValue.Ticks)
                return false;
            parsed = new SearchCursor(
                RoundScore(score),
                new DateTimeOffset(ticks, TimeSpan.Zero),
                id,
                new DateTimeOffset(nowTicks, TimeSpan.Zero));
            return true;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            return false;
        }
    }

    internal static string[] ResolveResourceTypes(string? normalizedType) => normalizedType switch
    {
        null => SearchDocumentTypes.All,
        "workspace" => [SearchDocumentTypes.Workspace],
        "project" => [SearchDocumentTypes.Project],
        "requirement" => [SearchDocumentTypes.Requirement],
        "task" => [SearchDocumentTypes.Task],
        "document" or "markdown" or "html" => [SearchDocumentTypes.Document],
        "image" or "asset" => [SearchDocumentTypes.Asset],
        "site" => [SearchDocumentTypes.Site],
        _ => []
    };

    internal static FileNodeKind? ResolveFileKindFilter(string? normalizedType) => normalizedType switch
    {
        "markdown" => FileNodeKind.Markdown,
        "html" => FileNodeKind.Html,
        "image" => FileNodeKind.Image,
        "asset" => FileNodeKind.Asset,
        _ => null
    };

    internal static string? BuildSnippet(string? source, IReadOnlyList<string> highlightTerms, int maxLength = DefaultSnippetLength)
    {
        if (string.IsNullOrWhiteSpace(source) || maxLength <= 0)
            return null;

        var clean = SearchDocumentWriter.CollapseWhitespace(source);
        if (clean.Length == 0)
            return null;

        if (clean.Length <= maxLength)
            return clean;

        var matchIndex = -1;
        foreach (var term in highlightTerms)
        {
            if (string.IsNullOrWhiteSpace(term))
                continue;
            var idx = clean.IndexOf(term, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0 && (matchIndex < 0 || idx < matchIndex))
                matchIndex = idx;
        }

        if (matchIndex < 0)
            return SearchDocumentWriter.TruncateSurrogateSafe(clean, maxLength) + "…";

        var lead = Math.Max(0, maxLength / 3);
        var start = Math.Max(0, matchIndex - lead);
        if (start + maxLength > clean.Length)
            start = Math.Max(0, clean.Length - maxLength);

        if (start > 0 && char.IsLowSurrogate(clean[start]))
            start--;

        var length = Math.Min(maxLength, clean.Length - start);
        var slice = SearchDocumentWriter.TruncateSurrogateSafe(clean.Substring(start, length), length).Trim();
        if (slice.Length == 0)
            return null;

        var prefix = start > 0 ? "…" : string.Empty;
        var suffix = start + length < clean.Length ? "…" : string.Empty;
        return prefix + slice + suffix;
    }

    public async Task<UnifiedSearchResult> SearchAsync(UnifiedSearchRequest request, CancellationToken ct = default)
    {
        var q = string.IsNullOrWhiteSpace(request.Query) ? null : request.Query.Trim();
        var tag = string.IsNullOrWhiteSpace(request.Tag) ? null : request.Tag.Trim();
        var normalizedType = NormalizeTypeFilter(request.Type);
        var limit = Math.Clamp(request.Limit, 1, MaxLimit);

        if ((q is null && tag is null) || q?.Length > MaxQueryLength || tag?.Length > MaxTagLength
            || !IsValidTypeFilter(normalizedType) || request.WorkspaceId == Guid.Empty)
            throw new ArgumentException("Invalid search parameters.");

        SearchCursor? parsedCursor = null;
        if (!string.IsNullOrWhiteSpace(request.Cursor))
        {
            if (!TryDecodeCursor(request.Cursor, out var decoded))
                throw new ArgumentException("Malformed search cursor.", nameof(request));
            parsedCursor = decoded;
        }

        // Format-only or control-only query (e.g. "\u200B") normalizes to empty;
        // never fall through to returning the entire scope when no tag is given.
        var normalizedQuery = q is null ? null : CjkBigramSearchTokenizer.Normalize(q).Trim();
        if (q is not null && string.IsNullOrEmpty(normalizedQuery) && tag is null)
            return new UnifiedSearchResult([], null, false);
        var effectiveQuery = string.IsNullOrEmpty(normalizedQuery) ? null : q;

        var requestedTypes = ResolveResourceTypes(normalizedType);
        if (requestedTypes.Length == 0)
            return new UnifiedSearchResult([], null, false);

        // Stage 1: pre-resolve LocalOwner visible containers.
        var workspaceScoped = request.WorkspaceId.HasValue;
        Guid[] workspaceIds = [];
        if (requestedTypes.Any(t => t is SearchDocumentTypes.Workspace or SearchDocumentTypes.Document or SearchDocumentTypes.Asset))
        {
            var readableWs = WorkspaceAccessService.ReadableBy(db, request.ActorUserId);
            if (request.WorkspaceId is Guid scopedWsId)
                readableWs = readableWs.Where(w => w.Id == scopedWsId);
            workspaceIds = await readableWs.Select(w => w.Id).ToArrayAsync(ct);
        }

        Guid[] projectIds = [];
        if (!workspaceScoped && requestedTypes.Any(SearchDocumentTypes.IsTrackingType))
        {
            projectIds = await projectAccess.ProjectsFor(request.ActorUserId)
                .Select(p => p.Id)
                .ToArrayAsync(ct);
        }

        Guid[] siteIds = [];
        if (!workspaceScoped && requestedTypes.Contains(SearchDocumentTypes.Site, StringComparer.Ordinal))
        {
            siteIds = await SiteAccessService.ReadableBy(db, request.ActorUserId)
                .Select(s => s.Id)
                .ToArrayAsync(ct);
        }

        var activeTypes = new List<string>(requestedTypes.Length);
        foreach (var t in requestedTypes)
        {
            var allowed = t switch
            {
                SearchDocumentTypes.Workspace or SearchDocumentTypes.Document or SearchDocumentTypes.Asset => workspaceIds.Length > 0,
                SearchDocumentTypes.Project or SearchDocumentTypes.Requirement or SearchDocumentTypes.Task => projectIds.Length > 0,
                SearchDocumentTypes.Site => siteIds.Length > 0,
                _ => false
            };
            if (allowed)
                activeTypes.Add(t);
        }

        if (activeTypes.Count == 0)
            return new UnifiedSearchResult([], null, false);

        // Stage 2: single-SQL matched_ids UNION CTE + live entity/security/tag gates + 5-part keyset cursor pagination.
        var now = parsedCursor?.SnapshotNow ?? clock.GetUtcNow();
        var tsQuery = effectiveQuery is null ? null : CjkBigramSearchTokenizer.ParseTsQuery(tokenizer, effectiveQuery, exactPhrase: false);
        var highlightTerms = effectiveQuery is null ? [] : tokenizer.ExtractHighlightTerms(effectiveQuery);
        var fileKindFilter = ResolveFileKindFilter(normalizedType);
        var riskTag = ContentSecurityScanner.IsHighRiskTag(tag);

        var parameters = new List<NpgsqlParameter>
        {
            new("activeTypes", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = activeTypes.ToArray() },
            new("now", NpgsqlDbType.TimestampTz) { Value = now.ToUniversalTime() },
            new("fetchLimit", NpgsqlDbType.Integer) { Value = limit + 1 },
            new("filePolicyVersion", NpgsqlDbType.Varchar) { Value = DeepSeekSummaryClient.PolicyVersion },
            new("sitePolicyVersion", NpgsqlDbType.Varchar) { Value = SiteSearchProjection.CurrentPolicyVersion },
            new("noChunksErrorCode", NpgsqlDbType.Varchar) { Value = FileSearchChunkMaintenance.NoChunksErrorCode }
        };

        var scopeClauses = new List<string>(3);
        var wsActiveTypes = activeTypes.Where(t => t is SearchDocumentTypes.Workspace or SearchDocumentTypes.Document or SearchDocumentTypes.Asset).ToArray();
        if (wsActiveTypes.Length > 0 && workspaceIds.Length > 0)
        {
            parameters.Add(new NpgsqlParameter("workspaceIds", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = workspaceIds });
            parameters.Add(new NpgsqlParameter("wsTypes", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = wsActiveTypes });
            scopeClauses.Add("""(sd."ResourceType" = ANY(@wsTypes) AND sd."ContainerId" = ANY(@workspaceIds))""");
        }
        var projActiveTypes = activeTypes.Where(SearchDocumentTypes.IsTrackingType).ToArray();
        if (projActiveTypes.Length > 0 && projectIds.Length > 0)
        {
            parameters.Add(new NpgsqlParameter("projectIds", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = projectIds });
            parameters.Add(new NpgsqlParameter("projTypes", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = projActiveTypes });
            scopeClauses.Add("""(sd."ResourceType" = ANY(@projTypes) AND sd."ContainerId" = ANY(@projectIds))""");
        }
        if (activeTypes.Contains(SearchDocumentTypes.Site, StringComparer.Ordinal) && siteIds.Length > 0)
        {
            parameters.Add(new NpgsqlParameter("siteIds", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = siteIds });
            scopeClauses.Add("""(sd."ResourceType" = 'site' AND sd."ContainerId" = ANY(@siteIds))""");
        }

        // Universal live active source entity existence checks so stale/soft-deleted/archived rows
        // can never appear or consume LIMIT slots.
        var liveClauses = new List<string>(6);
        if (activeTypes.Contains(SearchDocumentTypes.Workspace, StringComparer.Ordinal))
        {
            liveClauses.Add("""(sd."ResourceType" = 'workspace' AND EXISTS (SELECT 1 FROM workspaces w WHERE w."Id" = sd."ResourceId" AND w."ArchivedAt" IS NULL))""");
        }
        if (activeTypes.Contains(SearchDocumentTypes.Project, StringComparer.Ordinal))
        {
            liveClauses.Add("""(sd."ResourceType" = 'project' AND EXISTS (SELECT 1 FROM projects p WHERE p."Id" = sd."ResourceId" AND p."ArchivedAt" IS NULL))""");
        }
        if (activeTypes.Contains(SearchDocumentTypes.Requirement, StringComparer.Ordinal))
        {
            liveClauses.Add("""(sd."ResourceType" = 'requirement' AND EXISTS (SELECT 1 FROM project_requirements pr WHERE pr."Id" = sd."ResourceId" AND pr."ProjectId" = sd."ContainerId"))""");
        }
        if (activeTypes.Contains(SearchDocumentTypes.Task, StringComparer.Ordinal))
        {
            liveClauses.Add("""(sd."ResourceType" = 'task' AND EXISTS (SELECT 1 FROM project_tasks pt WHERE pt."Id" = sd."ResourceId" AND pt."ProjectId" = sd."ContainerId"))""");
        }
        var activeFileTypes = activeTypes.Where(t => t is SearchDocumentTypes.Document or SearchDocumentTypes.Asset).ToArray();
        if (activeFileTypes.Length > 0)
        {
            parameters.Add(new NpgsqlParameter("liveFileTypes", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = activeFileTypes });
            if (fileKindFilter.HasValue)
            {
                parameters.Add(new NpgsqlParameter("fileKind", NpgsqlDbType.Integer) { Value = (int)fileKindFilter.Value });
                liveClauses.Add("""(sd."ResourceType" = ANY(@liveFileTypes) AND EXISTS (SELECT 1 FROM file_nodes fn WHERE fn."Id" = sd."ResourceId" AND fn."WorkspaceId" = sd."ContainerId" AND fn."DeletedAt" IS NULL AND fn."Kind" = @fileKind))""");
            }
            else
            {
                liveClauses.Add("""(sd."ResourceType" = ANY(@liveFileTypes) AND EXISTS (SELECT 1 FROM file_nodes fn WHERE fn."Id" = sd."ResourceId" AND fn."WorkspaceId" = sd."ContainerId" AND fn."DeletedAt" IS NULL))""");
            }
        }
        if (activeTypes.Contains(SearchDocumentTypes.Site, StringComparer.Ordinal))
        {
            liveClauses.Add("""(sd."ResourceType" = 'site' AND EXISTS (SELECT 1 FROM sites s WHERE s."Id" = sd."ResourceId"))""");
        }

        var whereClauses = new List<string>(5)
        {
            """sd."ResourceType" = ANY(@activeTypes)""",
            "(" + string.Join(" OR ", scopeClauses) + ")",
            "(" + string.Join(" OR ", liveClauses) + ")"
        };

        if (tag is not null)
        {
            parameters.Add(new NpgsqlParameter("tag", NpgsqlDbType.Text) { Value = tag });
            // GIN pre-filter using ix_search_docs_tags_gin.
            whereClauses.Add("""sd."Tags" @> ARRAY[@tag]::text[]""");

            // Live tag/risk verification so stale generated tags in sd."Tags" never match
            // after risk escalation, policy change, SecurityScannedAt clearing, or revision change.
            if (riskTag)
            {
                whereClauses.Add("""
                    (
                        sd."ResourceType" NOT IN ('document', 'site')
                        OR (sd."ResourceType" = 'document' AND EXISTS (
                            SELECT 1 FROM file_nodes fn
                            JOIN file_search_projections fp ON fp."FileNodeId" = fn."Id"
                            WHERE fn."Id" = sd."ResourceId"
                              AND fn."DeletedAt" IS NULL
                              AND fn."CurrentRevisionId" IS NOT NULL
                              AND fp."TargetRevisionId" = fn."CurrentRevisionId"
                              AND fp."SecurityRiskLevel" = 'high'
                              AND fp."Tags" @> ARRAY[@tag]::text[]
                        ))
                        OR (sd."ResourceType" = 'site' AND EXISTS (
                            SELECT 1 FROM sites s
                            JOIN site_search_projections sp ON sp."SiteId" = s."Id"
                            WHERE s."Id" = sd."ResourceId"
                              AND s."CurrentReleaseId" IS NOT NULL
                              AND sp."TargetReleaseId" = s."CurrentReleaseId"
                              AND sp."SecurityRiskLevel" = 'high'
                              AND sp."Tags" @> ARRAY[@tag]::text[]
                        ))
                    )
                    """);
            }
            else
            {
                whereClauses.Add("""
                    (
                        sd."ResourceType" NOT IN ('document', 'site')
                        OR (sd."ResourceType" = 'document' AND EXISTS (
                            SELECT 1 FROM file_nodes fn
                            LEFT JOIN file_search_projections fp ON fp."FileNodeId" = fn."Id"
                            WHERE fn."Id" = sd."ResourceId"
                              AND fn."DeletedAt" IS NULL
                              AND (
                                  fn."Tags" @> ARRAY[@tag]::text[]
                                  OR (
                                      fp."FileNodeId" IS NOT NULL
                                      AND fn."CurrentRevisionId" IS NOT NULL
                                      AND fp."TargetRevisionId" = fn."CurrentRevisionId"
                                      AND fp."IndexedRevisionId" = fn."CurrentRevisionId"
                                      AND fp."LexicalRevisionId" = fn."CurrentRevisionId"
                                      AND fp."LexicalState" = 2
                                      AND fp."LexicalPolicyVersion" = @filePolicyVersion
                                      AND fp."GeneratedRevisionId" IS NOT NULL
                                      AND fp."PolicyVersion" = @filePolicyVersion
                                      AND fp."State" = 2
                                      AND fp."SecurityScannedAt" IS NOT NULL
                                      AND fp."SecurityRiskLevel" = 'none'
                                      AND (fp."LastErrorCode" IS NULL OR fp."LastErrorCode" = @noChunksErrorCode)
                                      AND fp."Tags" @> ARRAY[@tag]::text[]
                                  )
                              )
                        ))
                        OR (sd."ResourceType" = 'site' AND EXISTS (
                            SELECT 1 FROM sites s
                            LEFT JOIN site_search_projections sp ON sp."SiteId" = s."Id"
                            WHERE s."Id" = sd."ResourceId"
                              AND (
                                  s."Tags" @> ARRAY[@tag]::text[]
                                  OR (
                                      sp."SiteId" IS NOT NULL
                                      AND s."CurrentReleaseId" IS NOT NULL
                                      AND sp."TargetReleaseId" = s."CurrentReleaseId"
                                      AND sp."IndexedReleaseId" = s."CurrentReleaseId"
                                      AND sp."LexicalReleaseId" = s."CurrentReleaseId"
                                      AND sp."LexicalState" = 2
                                      AND sp."LexicalPolicyVersion" = @sitePolicyVersion
                                      AND sp."GeneratedReleaseId" IS NOT NULL
                                      AND sp."PolicyVersion" = @sitePolicyVersion
                                      AND sp."State" = 2
                                      AND sp."SecurityScannedAt" IS NOT NULL
                                      AND sp."SecurityRiskLevel" = 'none'
                                      AND sp."LastErrorCode" IS NULL
                                      AND sp."Tags" @> ARRAY[@tag]::text[]
                                  )
                              )
                        ))
                    )
                    """);
            }
        }

        var baseWhereSql = string.Join("\n          AND ", whereClauses);

        // Enforce live lexical/security validity across SearchVector, Title/LIKE/trgm, and chunk branches
        // against current FileNodes.CurrentRevisionId / Sites.CurrentReleaseId.
        // Only pure metadata-only rows with sd."LexicalRevisionId" IS NULL bypass the projection check;
        // any row carrying a cached lexical revision/release MUST match the live current revision/release
        // and satisfy LexicalState = 2, current LexicalPolicyVersion, RiskNone, and SecurityScannedAt IS NOT NULL.
        const string lexicalSecurityGateSql = """
            (
                sd."ResourceType" NOT IN ('document', 'site')
                OR (sd."ResourceType" = 'document' AND (
                    sd."LexicalRevisionId" IS NULL
                    OR EXISTS (
                        SELECT 1 FROM file_nodes fn
                        JOIN file_search_projections fp ON fp."FileNodeId" = fn."Id"
                        WHERE fn."Id" = sd."ResourceId"
                          AND fn."DeletedAt" IS NULL
                          AND fn."CurrentRevisionId" IS NOT NULL
                          AND sd."LexicalRevisionId" = fn."CurrentRevisionId"
                          AND fp."TargetRevisionId" = fn."CurrentRevisionId"
                          AND fp."IndexedRevisionId" = fn."CurrentRevisionId"
                          AND fp."LexicalRevisionId" = fn."CurrentRevisionId"
                          AND fp."LexicalState" = 2
                          AND fp."LexicalPolicyVersion" = @filePolicyVersion
                          AND fp."SecurityRiskLevel" = 'none'
                          AND fp."SecurityScannedAt" IS NOT NULL
                    )
                ))
                OR (sd."ResourceType" = 'site' AND (
                    sd."LexicalRevisionId" IS NULL
                    OR EXISTS (
                        SELECT 1 FROM sites s
                        JOIN site_search_projections sp ON sp."SiteId" = s."Id"
                        WHERE s."Id" = sd."ResourceId"
                          AND s."CurrentReleaseId" IS NOT NULL
                          AND sd."LexicalRevisionId" = s."CurrentReleaseId"
                          AND sp."TargetReleaseId" = s."CurrentReleaseId"
                          AND sp."IndexedReleaseId" = s."CurrentReleaseId"
                          AND sp."LexicalReleaseId" = s."CurrentReleaseId"
                          AND sp."LexicalState" = 2
                          AND sp."LexicalPolicyVersion" = @sitePolicyVersion
                          AND sp."SecurityRiskLevel" = 'none'
                          AND sp."SecurityScannedAt" IS NOT NULL
                    )
                ))
            )
            """;

        string? candidateUnionSql = null;
        string scoreExpression;
        if (!string.IsNullOrEmpty(effectiveQuery) && !string.IsNullOrEmpty(normalizedQuery))
        {
            var escaped = EscapeLikePattern(normalizedQuery);
            parameters.Add(new NpgsqlParameter("exact", NpgsqlDbType.Text) { Value = normalizedQuery });
            parameters.Add(new NpgsqlParameter("prefix", NpgsqlDbType.Text) { Value = escaped + "%" });
            parameters.Add(new NpgsqlParameter("contains", NpgsqlDbType.Text) { Value = "%" + escaped + "%" });

            var unionBranches = new List<string>(5);
            if (tsQuery is not null)
            {
                parameters.Add(new NpgsqlParameter("tsquery", NpgsqlDbType.TsQuery) { Value = tsQuery });
                unionBranches.Add($"""
                    SELECT sd."Id"
                    FROM search_documents sd
                    WHERE {baseWhereSql}
                      AND {lexicalSecurityGateSql}
                      AND sd."SearchVector" @@ @tsquery
                    """);
            }

            if (normalizedQuery.Length >= 3)
            {
                unionBranches.Add($"""
                    SELECT sd."Id"
                    FROM search_documents sd
                    WHERE {baseWhereSql}
                      AND {lexicalSecurityGateSql}
                      AND lower(sd."Title") LIKE @contains ESCAPE '\'
                    """);
                unionBranches.Add($"""
                    SELECT sd."Id"
                    FROM search_documents sd
                    WHERE {baseWhereSql}
                      AND {lexicalSecurityGateSql}
                      AND lower(sd."Title") % @exact
                    """);
            }
            else if (tsQuery is null)
            {
                unionBranches.Add($"""
                    SELECT sd."Id"
                    FROM search_documents sd
                    WHERE {baseWhereSql}
                      AND {lexicalSecurityGateSql}
                      AND lower(sd."Title") LIKE @contains ESCAPE '\'
                    """);
            }

            if (tsQuery is not null && activeTypes.Contains(SearchDocumentTypes.Document, StringComparer.Ordinal))
            {
                unionBranches.Add($"""
                    SELECT sd."Id"
                    FROM file_search_chunks fc
                    JOIN file_nodes fn
                      ON fn."Id" = fc."FileNodeId"
                     AND fn."DeletedAt" IS NULL
                     AND fn."CurrentRevisionId" = fc."RevisionId"
                    JOIN search_documents sd
                      ON sd."ResourceType" = 'document'
                     AND sd."ResourceId" = fc."FileNodeId"
                     AND sd."LexicalRevisionId" = fc."RevisionId"
                    JOIN file_search_projections fp
                      ON fp."FileNodeId" = fc."FileNodeId"
                     AND fp."TargetRevisionId" = fn."CurrentRevisionId"
                     AND fp."IndexedRevisionId" = fn."CurrentRevisionId"
                     AND fp."LexicalRevisionId" = fc."RevisionId"
                    WHERE fc."TokenizedVector" IS NOT NULL
                      AND fc."TokenizedVector" @@ @tsquery
                      AND fp."LexicalState" = 2
                      AND fp."LexicalPolicyVersion" = @filePolicyVersion
                      AND fp."SecurityRiskLevel" = 'none'
                      AND fp."SecurityScannedAt" IS NOT NULL
                      AND {baseWhereSql}
                    """);
            }

            if (tsQuery is not null && activeTypes.Contains(SearchDocumentTypes.Site, StringComparer.Ordinal))
            {
                unionBranches.Add($"""
                    SELECT sd."Id"
                    FROM site_search_chunks sc
                    JOIN sites s
                      ON s."Id" = sc."SiteId"
                     AND s."CurrentReleaseId" = sc."ReleaseId"
                    JOIN search_documents sd
                      ON sd."ResourceType" = 'site'
                     AND sd."ResourceId" = sc."SiteId"
                     AND sd."LexicalRevisionId" = sc."ReleaseId"
                    JOIN site_search_projections sp
                      ON sp."SiteId" = sc."SiteId"
                     AND sp."TargetReleaseId" = s."CurrentReleaseId"
                     AND sp."IndexedReleaseId" = s."CurrentReleaseId"
                     AND sp."LexicalReleaseId" = sc."ReleaseId"
                    WHERE sc."SearchVector" @@ @tsquery
                      AND sp."LexicalState" = 2
                      AND sp."LexicalPolicyVersion" = @sitePolicyVersion
                      AND sp."SecurityRiskLevel" = 'none'
                      AND sp."SecurityScannedAt" IS NOT NULL
                      AND {baseWhereSql}
                    """);
            }

            candidateUnionSql = string.Join("\n                UNION\n", unionBranches);
            var rankExpr = tsQuery is not null
                ? """ts_rank_cd(sd."SearchVector", @tsquery, 32) * 10.0"""
                : "0.0";
            scoreExpression = $"""
                ROUND((
                    {rankExpr}
                    + CASE WHEN lower(sd."Title") = @exact THEN 8.0
                           WHEN lower(sd."Title") LIKE @prefix ESCAPE '\' THEN 4.0
                           WHEN lower(sd."Title") LIKE @contains ESCAPE '\' THEN 2.0
                           ELSE 0.0 END
                    + similarity(lower(sd."Title"), @exact) * 2.0
                    + 0.5 / (1.0 + GREATEST(0.0, EXTRACT(EPOCH FROM (@now - sd."UpdatedAt")) / 86400.0) / 30.0)
                )::numeric, 6)::double precision
                """;
        }
        else
        {
            scoreExpression = """
                ROUND((
                    0.5 / (1.0 + GREATEST(0.0, EXTRACT(EPOCH FROM (@now - sd."UpdatedAt")) / 86400.0) / 30.0)
                )::numeric, 6)::double precision
                """;
        }

        var cursorWhere = string.Empty;
        if (parsedCursor is { } cursor)
        {
            parameters.Add(new NpgsqlParameter("cursorScore", NpgsqlDbType.Double) { Value = cursor.Score });
            parameters.Add(new NpgsqlParameter("cursorUpdatedAt", NpgsqlDbType.TimestampTz) { Value = cursor.UpdatedAt.ToUniversalTime() });
            parameters.Add(new NpgsqlParameter("cursorId", NpgsqlDbType.Uuid) { Value = cursor.Id });
            cursorWhere = """
                WHERE ("Score" < @cursorScore)
                   OR ("Score" = @cursorScore AND "UpdatedAt" < @cursorUpdatedAt)
                   OR ("Score" = @cursorScore AND "UpdatedAt" = @cursorUpdatedAt AND "Id" > @cursorId)
                """;
        }

        var sql = candidateUnionSql is not null
            ? $"""
            WITH matched_ids AS (
                {candidateUnionSql}
            ),
            scored AS (
                SELECT
                    sd."Id",
                    sd."ResourceType",
                    sd."ResourceId",
                    sd."ContainerId",
                    sd."CanonicalPath",
                    sd."Title",
                    sd."SnippetSource",
                    sd."Tags",
                    sd."Status",
                    sd."SecurityRiskLevel",
                    sd."LexicalRevisionId",
                    sd."UpdatedAt",
                    {scoreExpression} AS "Score"
                FROM matched_ids m
                JOIN search_documents sd ON sd."Id" = m."Id"
            )
            SELECT
                "Id", "ResourceType", "ResourceId", "ContainerId", "CanonicalPath",
                "Title", "SnippetSource", "Tags", "Status", "SecurityRiskLevel",
                "LexicalRevisionId", "UpdatedAt", "Score"
            FROM scored
            {cursorWhere}
            ORDER BY "Score" DESC, "UpdatedAt" DESC, "Id" ASC
            LIMIT @fetchLimit
            """
            : $"""
            WITH scored AS (
                SELECT
                    sd."Id",
                    sd."ResourceType",
                    sd."ResourceId",
                    sd."ContainerId",
                    sd."CanonicalPath",
                    sd."Title",
                    sd."SnippetSource",
                    sd."Tags",
                    sd."Status",
                    sd."SecurityRiskLevel",
                    sd."LexicalRevisionId",
                    sd."UpdatedAt",
                    {scoreExpression} AS "Score"
                FROM search_documents sd
                WHERE {baseWhereSql}
            )
            SELECT
                "Id", "ResourceType", "ResourceId", "ContainerId", "CanonicalPath",
                "Title", "SnippetSource", "Tags", "Status", "SecurityRiskLevel",
                "LexicalRevisionId", "UpdatedAt", "Score"
            FROM scored
            {cursorWhere}
            ORDER BY "Score" DESC, "UpdatedAt" DESC, "Id" ASC
            LIMIT @fetchLimit
            """;

        var rows = await db.Database.SqlQueryRaw<SearchCandidateRow>(sql, parameters.ToArray<object>())
            .ToListAsync(ct);

        var hasMore = rows.Count > limit;
        if (hasMore)
            rows.RemoveAt(rows.Count - 1);

        if (rows.Count == 0)
            return new UnifiedSearchResult([], null, false);

        var nextCursor = hasMore
            ? EncodeCursor(rows[^1].Score, rows[^1].UpdatedAt, rows[^1].Id, now)
            : null;

        // Stage 3: batch metadata hydration + live entity enforcement + safe chunk snippet/path lookup.
        var hits = await HydrateHitsAsync(rows, tsQuery, highlightTerms, request.IncludeSnippets, ct);
        return new UnifiedSearchResult(hits, nextCursor, hasMore);
    }

    private async Task<List<SearchHit>> HydrateHitsAsync(
        List<SearchCandidateRow> rows,
        NpgsqlTsQuery? tsQuery,
        string[] highlightTerms,
        bool includeSnippets,
        CancellationToken ct)
    {
        var wsIds = rows.Where(r => r.ResourceType == SearchDocumentTypes.Workspace).Select(r => r.ResourceId).Distinct().ToArray();
        var projIds = rows.Where(r => r.ResourceType == SearchDocumentTypes.Project).Select(r => r.ResourceId).Distinct().ToArray();
        var reqIds = rows.Where(r => r.ResourceType == SearchDocumentTypes.Requirement).Select(r => r.ResourceId).Distinct().ToArray();
        var taskIds = rows.Where(r => r.ResourceType == SearchDocumentTypes.Task).Select(r => r.ResourceId).Distinct().ToArray();
        var fileIds = rows.Where(r => r.ResourceType is SearchDocumentTypes.Document or SearchDocumentTypes.Asset).Select(r => r.ResourceId).Distinct().ToArray();
        var docIds = rows.Where(r => r.ResourceType == SearchDocumentTypes.Document).Select(r => r.ResourceId).Distinct().ToArray();
        var siteIds = rows.Where(r => r.ResourceType == SearchDocumentTypes.Site).Select(r => r.ResourceId).Distinct().ToArray();

        var workspaces = wsIds.Length == 0
            ? []
            : await db.Workspaces.AsNoTracking()
                .Where(w => wsIds.Contains(w.Id) && w.ArchivedAt == null)
                .ToDictionaryAsync(w => w.Id, ct);

        var projects = projIds.Length == 0
            ? []
            : await db.Projects.AsNoTracking()
                .Where(p => projIds.Contains(p.Id) && p.ArchivedAt == null)
                .ToDictionaryAsync(p => p.Id, ct);

        var requirements = reqIds.Length == 0
            ? []
            : await db.ProjectRequirements.AsNoTracking()
                .Where(r => reqIds.Contains(r.Id))
                .ToDictionaryAsync(r => r.Id, ct);

        var tasks = taskIds.Length == 0
            ? []
            : await db.ProjectTasks.AsNoTracking()
                .Where(t => taskIds.Contains(t.Id))
                .ToDictionaryAsync(t => t.Id, ct);

        var taskTags = taskIds.Length == 0
            ? []
            : (await db.TaskTags.AsNoTracking()
                .Where(t => taskIds.Contains(t.TaskId))
                .OrderBy(t => t.TaskId).ThenBy(t => t.SortOrder).ThenBy(t => t.TagKey)
                .Select(t => new { t.TaskId, t.Tag })
                .ToListAsync(ct))
                .GroupBy(x => x.TaskId)
                .ToDictionary(g => g.Key, g => g.Select(x => x.Tag).ToArray());

        var files = fileIds.Length == 0
            ? []
            : await db.FileNodes.AsNoTracking()
                .Where(n => fileIds.Contains(n.Id) && n.DeletedAt == null)
                .ToDictionaryAsync(n => n.Id, ct);

        var fileProjs = docIds.Length == 0
            ? []
            : await db.FileSearchProjections.AsNoTracking()
                .Where(p => docIds.Contains(p.FileNodeId))
                .ToDictionaryAsync(p => p.FileNodeId, ct);

        var sites = siteIds.Length == 0
            ? []
            : await db.Sites.AsNoTracking()
                .Where(s => siteIds.Contains(s.Id))
                .ToDictionaryAsync(s => s.Id, ct);

        var siteProjs = siteIds.Length == 0
            ? []
            : await db.SiteSearchProjections.AsNoTracking()
                .Where(p => siteIds.Contains(p.SiteId))
                .ToDictionaryAsync(p => p.SiteId, ct);

        // MINOR 2: Preserve full canonical paths up to MaxResolvedPathLength (2048) when truncated at 1023/1024 in search_documents.
        var longFilePaths = new Dictionary<Guid, string>();
        var truncatedFileRows = rows
            .Where(r => r.ResourceType is SearchDocumentTypes.Document or SearchDocumentTypes.Asset
                && r.CanonicalPath?.Length >= SearchDocumentWriter.MaxCanonicalPathLength - 1
                && files.ContainsKey(r.ResourceId))
            .ToArray();
        if (truncatedFileRows.Length > 0)
        {
            foreach (var grp in truncatedFileRows.GroupBy(r => files[r.ResourceId].WorkspaceId))
            {
                var ids = grp.Select(r => r.ResourceId).Distinct().ToArray();
                var resolved = await ResolveLongFilePathsAsync(grp.Key, ids, ct);
                foreach (var kv in resolved)
                    longFilePaths[kv.Key] = kv.Value;
            }
        }

        var longProjectPaths = new Dictionary<Guid, string>();
        var truncatedProjIds = rows
            .Where(r => SearchDocumentTypes.IsTrackingType(r.ResourceType)
                && r.CanonicalPath?.Length >= SearchDocumentWriter.MaxCanonicalPathLength - 1)
            .Select(r => r.ResourceType == SearchDocumentTypes.Project ? r.ResourceId : r.ContainerId)
            .Distinct()
            .ToArray();
        if (truncatedProjIds.Length > 0)
            longProjectPaths = await ResolveLongProjectPathsAsync(truncatedProjIds, ct);

        Dictionary<Guid, DocChunkSnippetRow> docChunks = [];
        Dictionary<Guid, SiteChunkSnippetRow> siteChunks = [];

        if (includeSnippets && tsQuery is not null)
        {
            if (docIds.Length > 0)
            {
                var docChunkRows = await db.Database.SqlQueryRaw<DocChunkSnippetRow>("""
                    SELECT DISTINCT ON (fc."FileNodeId")
                        fc."FileNodeId",
                        fc."RevisionId",
                        fc."HeadingPath",
                        fc."ContentText"
                    FROM file_search_chunks fc
                    JOIN file_nodes fn
                      ON fn."Id" = fc."FileNodeId"
                     AND fn."DeletedAt" IS NULL
                     AND fn."CurrentRevisionId" = fc."RevisionId"
                    JOIN file_search_projections fp
                      ON fp."FileNodeId" = fc."FileNodeId"
                     AND fp."TargetRevisionId" = fn."CurrentRevisionId"
                     AND fp."IndexedRevisionId" = fn."CurrentRevisionId"
                     AND fp."LexicalRevisionId" = fc."RevisionId"
                    WHERE fc."FileNodeId" = ANY(@ids)
                      AND fc."TokenizedVector" IS NOT NULL
                      AND fc."TokenizedVector" @@ @tsquery
                      AND fp."LexicalState" = 2
                      AND fp."LexicalPolicyVersion" = @policyVersion
                      AND fp."SecurityRiskLevel" = 'none'
                      AND fp."SecurityScannedAt" IS NOT NULL
                    ORDER BY fc."FileNodeId", ts_rank_cd(fc."TokenizedVector", @tsquery) DESC, fc."ChunkIndex" ASC
                    """,
                    new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = docIds },
                    new NpgsqlParameter("tsquery", NpgsqlDbType.TsQuery) { Value = tsQuery },
                    new NpgsqlParameter("policyVersion", NpgsqlDbType.Varchar) { Value = DeepSeekSummaryClient.PolicyVersion })
                    .ToListAsync(ct);
                docChunks = docChunkRows.ToDictionary(r => r.FileNodeId);
            }

            if (siteIds.Length > 0)
            {
                var siteChunkRows = await db.Database.SqlQueryRaw<SiteChunkSnippetRow>("""
                    SELECT DISTINCT ON (sc."SiteId")
                        sc."SiteId",
                        sc."ReleaseId",
                        sc."PagePath",
                        sc."HeadingPath",
                        sc."ContentText"
                    FROM site_search_chunks sc
                    JOIN sites s
                      ON s."Id" = sc."SiteId"
                     AND s."CurrentReleaseId" = sc."ReleaseId"
                    JOIN site_search_projections sp
                      ON sp."SiteId" = sc."SiteId"
                     AND sp."TargetReleaseId" = s."CurrentReleaseId"
                     AND sp."IndexedReleaseId" = s."CurrentReleaseId"
                     AND sp."LexicalReleaseId" = sc."ReleaseId"
                    WHERE sc."SiteId" = ANY(@ids)
                      AND sc."SearchVector" @@ @tsquery
                      AND sp."LexicalState" = 2
                      AND sp."LexicalPolicyVersion" = @policyVersion
                      AND sp."SecurityRiskLevel" = 'none'
                      AND sp."SecurityScannedAt" IS NOT NULL
                    ORDER BY sc."SiteId", ts_rank_cd(sc."SearchVector", @tsquery) DESC, sc."ChunkIndex" ASC
                    """,
                    new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = siteIds },
                    new NpgsqlParameter("tsquery", NpgsqlDbType.TsQuery) { Value = tsQuery },
                    new NpgsqlParameter("policyVersion", NpgsqlDbType.Varchar) { Value = SiteSearchProjection.CurrentPolicyVersion })
                    .ToListAsync(ct);
                siteChunks = siteChunkRows.ToDictionary(r => r.SiteId);
            }
        }

        var hits = new List<SearchHit>(rows.Count);
        foreach (var row in rows)
        {
            var score = RoundScore(row.Score);
            switch (row.ResourceType)
            {
                case SearchDocumentTypes.Workspace:
                {
                    if (!workspaces.TryGetValue(row.ResourceId, out var ws))
                        continue;
                    var snippet = includeSnippets ? BuildSnippet(ws.Description, highlightTerms) : null;
                    hits.Add(new SearchHit(
                        "workspace",
                        ws.Id,
                        null,
                        null,
                        null,
                        ws.Name,
                        ws.Description,
                        ws.Tags,
                        [],
                        null,
                        ContentSecurityScanner.RiskNone)
                    {
                        Score = score,
                        Snippet = snippet,
                        HighlightTerms = highlightTerms,
                        UpdatedAt = row.UpdatedAt
                    });
                    break;
                }
                case SearchDocumentTypes.Project:
                {
                    if (!projects.TryGetValue(row.ResourceId, out var proj))
                        continue;
                    var path = longProjectPaths.GetValueOrDefault(proj.Id) ?? row.CanonicalPath;
                    var snippet = includeSnippets ? BuildSnippet(proj.Description, highlightTerms) : null;
                    hits.Add(new SearchHit(
                        "project",
                        null,
                        null,
                        null,
                        path,
                        proj.Name,
                        proj.Description,
                        [],
                        [],
                        null,
                        ContentSecurityScanner.RiskNone)
                    {
                        Score = score,
                        Snippet = snippet,
                        HighlightTerms = highlightTerms,
                        ProjectId = proj.Id,
                        UpdatedAt = row.UpdatedAt
                    });
                    break;
                }
                case SearchDocumentTypes.Requirement:
                {
                    if (!requirements.TryGetValue(row.ResourceId, out var req))
                        continue;
                    var plainDesc = TaskContentPlainText.ExtractPlainText(req.Description, req.DescriptionFormat, 600);
                    var path = longProjectPaths.GetValueOrDefault(req.ProjectId) ?? row.CanonicalPath;
                    var snippet = includeSnippets ? BuildSnippet(row.SnippetSource.Length > 0 ? row.SnippetSource : plainDesc, highlightTerms) : null;
                    hits.Add(new SearchHit(
                        "requirement",
                        null,
                        null,
                        null,
                        path,
                        req.Title,
                        plainDesc,
                        row.Tags,
                        [],
                        null,
                        ContentSecurityScanner.RiskNone)
                    {
                        Score = score,
                        Snippet = snippet,
                        HighlightTerms = highlightTerms,
                        Status = req.Status,
                        ProjectId = req.ProjectId,
                        RequirementId = req.Id,
                        UpdatedAt = row.UpdatedAt
                    });
                    break;
                }
                case SearchDocumentTypes.Task:
                {
                    if (!tasks.TryGetValue(row.ResourceId, out var task))
                        continue;
                    var plainDesc = TaskContentPlainText.ExtractPlainText(task.Description, task.DescriptionFormat, 600);
                    var tags = taskTags.GetValueOrDefault(task.Id) ?? [];
                    var path = longProjectPaths.GetValueOrDefault(task.ProjectId) ?? row.CanonicalPath;
                    var snippet = includeSnippets ? BuildSnippet(row.SnippetSource.Length > 0 ? row.SnippetSource : plainDesc, highlightTerms) : null;
                    hits.Add(new SearchHit(
                        "task",
                        null,
                        null,
                        null,
                        path,
                        task.Title,
                        plainDesc,
                        tags,
                        [],
                        null,
                        ContentSecurityScanner.RiskNone)
                    {
                        Score = score,
                        Snippet = snippet,
                        HighlightTerms = highlightTerms,
                        Status = task.Status,
                        ProjectId = task.ProjectId,
                        RequirementId = task.RequirementId,
                        TaskId = task.Id,
                        UpdatedAt = row.UpdatedAt
                    });
                    break;
                }
                case SearchDocumentTypes.Document:
                case SearchDocumentTypes.Asset:
                {
                    if (!files.TryGetValue(row.ResourceId, out var node))
                        continue;
                    var pathMaybeTruncated = row.CanonicalPath?.Length >= SearchDocumentWriter.MaxCanonicalPathLength - 1;
                    var path = pathMaybeTruncated
                        ? (longFilePaths.TryGetValue(node.Id, out var resolvedPath) ? resolvedPath : null)
                        : row.CanonicalPath;
                    if (pathMaybeTruncated && path is null)
                        continue;

                    fileProjs.TryGetValue(row.ResourceId, out var proj);
                    var currentRev = node.CurrentRevisionId;
                    var isHighRisk = currentRev is Guid cr1 && proj is not null
                        && proj.TargetRevisionId == cr1
                        && proj.SecurityRiskLevel == ContentSecurityScanner.RiskHigh;
                    var lexicalValid = currentRev is Guid cr3 && proj is not null && !isHighRisk
                        && proj.TargetRevisionId == cr3
                        && proj.IndexedRevisionId == cr3
                        && proj.LexicalRevisionId == cr3
                        && proj.LexicalState == LexicalIndexState.Complete
                        && proj.LexicalPolicyVersion == DeepSeekSummaryClient.PolicyVersion
                        && proj.SecurityRiskLevel == ContentSecurityScanner.RiskNone
                        && proj.SecurityScannedAt is not null;
                    var hasSafeMeta = lexicalValid && currentRev is Guid cr2 && proj.HasSafeMetadata(cr2);
                    var riskLevel = isHighRisk ? ContentSecurityScanner.RiskHigh : ContentSecurityScanner.RiskNone;
                    var genTags = IndexMetadata.VisibleTags(proj?.Tags, hasSafeMeta, isHighRisk);
                    var summary = hasSafeMeta ? proj!.Summary : null;
                    docChunks.TryGetValue(row.ResourceId, out var chunk);
                    var matchedChunk = lexicalValid && chunk is not null && chunk.RevisionId == currentRev ? chunk : null;
                    var hitType = node.Kind.ToString().ToLowerInvariant();
                    // Never fall back to cached row.SnippetSource unless live lexicalValid AND revision matches currentRev.
                    var snippetSource = lexicalValid
                        ? matchedChunk?.ContentText ?? (hasSafeMeta ? proj!.Summary : null) ?? (row.LexicalRevisionId == currentRev ? row.SnippetSource : node.Description)
                        : node.Description;
                    var snippet = includeSnippets ? BuildSnippet(snippetSource, highlightTerms) : null;
                    hits.Add(new SearchHit(
                        hitType,
                        node.WorkspaceId,
                        null,
                        node.Id,
                        path,
                        node.Name,
                        node.Description,
                        node.Tags,
                        genTags,
                        summary,
                        riskLevel)
                    {
                        Score = score,
                        Snippet = snippet,
                        HighlightTerms = highlightTerms,
                        HeadingPath = matchedChunk is not null && !string.IsNullOrWhiteSpace(matchedChunk.HeadingPath) ? matchedChunk.HeadingPath : null,
                        UpdatedAt = row.UpdatedAt
                    });
                    break;
                }
                case SearchDocumentTypes.Site:
                {
                    if (!sites.TryGetValue(row.ResourceId, out var site))
                        continue;
                    siteProjs.TryGetValue(row.ResourceId, out var proj);
                    var currentRel = site.CurrentReleaseId;
                    var isHighRisk = currentRel is Guid cr1 && proj is not null
                        && proj.TargetReleaseId == cr1
                        && proj.SecurityRiskLevel == ContentSecurityScanner.RiskHigh;
                    var lexicalValid = currentRel is Guid cr3 && proj is not null && !isHighRisk
                        && proj.TargetReleaseId == cr3
                        && proj.IndexedReleaseId == cr3
                        && proj.LexicalReleaseId == cr3
                        && proj.LexicalState == LexicalIndexState.Complete
                        && proj.LexicalPolicyVersion == SiteSearchProjection.CurrentPolicyVersion
                        && proj.SecurityRiskLevel == ContentSecurityScanner.RiskNone
                        && proj.SecurityScannedAt is not null;
                    var hasSafeMeta = lexicalValid && currentRel is Guid cr2 && proj.HasSafeMetadata(cr2);
                    var riskLevel = isHighRisk ? ContentSecurityScanner.RiskHigh : ContentSecurityScanner.RiskNone;
                    var genTags = IndexMetadata.VisibleTags(proj?.Tags, hasSafeMeta, isHighRisk);
                    var summary = hasSafeMeta ? proj!.Summary : null;
                    siteChunks.TryGetValue(row.ResourceId, out var chunk);
                    var matchedChunk = lexicalValid && chunk is not null && chunk.ReleaseId == currentRel ? chunk : null;
                    // Never fall back to cached row.SnippetSource unless live lexicalValid AND release matches currentRel.
                    var snippetSource = lexicalValid
                        ? matchedChunk?.ContentText ?? (hasSafeMeta ? proj!.Summary : null) ?? (row.LexicalRevisionId == currentRel ? row.SnippetSource : site.Description)
                        : site.Description;
                    var snippet = includeSnippets ? BuildSnippet(snippetSource, highlightTerms) : null;
                    hits.Add(new SearchHit(
                        "site",
                        null,
                        site.Id,
                        null,
                        null,
                        site.Title,
                        site.Description,
                        site.Tags,
                        genTags,
                        summary,
                        riskLevel)
                    {
                        Score = score,
                        Snippet = snippet,
                        HighlightTerms = highlightTerms,
                        PagePath = matchedChunk is not null && !string.IsNullOrWhiteSpace(matchedChunk.PagePath) ? matchedChunk.PagePath : null,
                        HeadingPath = matchedChunk is not null && !string.IsNullOrWhiteSpace(matchedChunk.HeadingPath) ? matchedChunk.HeadingPath : null,
                        UpdatedAt = row.UpdatedAt
                    });
                    break;
                }
            }
        }
        return hits;
    }

    private async Task<Dictionary<Guid, string>> ResolveLongFilePathsAsync(
        Guid workspaceId,
        Guid[] nodeIds,
        CancellationToken ct)
    {
        if (nodeIds.Length == 0)
            return [];

        var rows = await db.Database.SqlQuery<LongPathRow>($"""
            WITH RECURSIVE tree AS (
                SELECT "Id", "ParentId", "Name", ''::text AS "Path"
                FROM file_nodes
                WHERE "WorkspaceId" = {workspaceId}
                  AND "ParentId" IS NULL
                  AND "DeletedAt" IS NULL
                UNION ALL
                SELECT c."Id", c."ParentId", c."Name",
                    CASE WHEN t."Path" = '' THEN c."Name" ELSE t."Path" || '/' || c."Name" END AS "Path"
                FROM file_nodes c
                JOIN tree t ON c."ParentId" = t."Id"
                WHERE c."DeletedAt" IS NULL
                  AND c."WorkspaceId" = {workspaceId}
            )
            SELECT "Id", "Path"
            FROM tree
            WHERE "Id" = ANY({nodeIds})
            """).ToListAsync(ct);

        return rows.ToDictionary(
            r => r.Id,
            r => SearchDocumentWriter.TruncateSurrogateSafe(r.Path, MaxResolvedPathLength));
    }

    private async Task<Dictionary<Guid, string>> ResolveLongProjectPathsAsync(
        Guid[] projectIds,
        CancellationToken ct)
    {
        if (projectIds.Length == 0)
            return [];

        var rows = await (
            from c in db.ProjectClosures.AsNoTracking()
            join a in db.Projects.AsNoTracking() on c.AncestorId equals a.Id
            where projectIds.Contains(c.DescendantId)
            orderby c.DescendantId, c.Depth descending
            select new { c.DescendantId, a.Name, c.Depth }
        ).ToListAsync(ct);

        return rows
            .GroupBy(r => r.DescendantId)
            .ToDictionary(
                g => g.Key,
                g => SearchDocumentWriter.TruncateSurrogateSafe(
                    string.Join(" / ", g.OrderByDescending(x => x.Depth).Select(x => x.Name)),
                    MaxResolvedPathLength));
    }

    private static string EscapeLikePattern(string value) =>
        value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private sealed class LongPathRow
    {
        public Guid Id { get; set; }
        public string Path { get; set; } = string.Empty;
    }

    private sealed class SearchCandidateRow
    {
        public Guid Id { get; set; }
        public string ResourceType { get; set; } = string.Empty;
        public Guid ResourceId { get; set; }
        public Guid ContainerId { get; set; }
        public string? CanonicalPath { get; set; }
        public string Title { get; set; } = string.Empty;
        public string SnippetSource { get; set; } = string.Empty;
        public string[] Tags { get; set; } = [];
        public string? Status { get; set; }
        public string SecurityRiskLevel { get; set; } = ContentSecurityScanner.RiskNone;
        public Guid? LexicalRevisionId { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
        public double Score { get; set; }
    }

    private sealed class DocChunkSnippetRow
    {
        public Guid FileNodeId { get; set; }
        public Guid RevisionId { get; set; }
        public string HeadingPath { get; set; } = string.Empty;
        public string ContentText { get; set; } = string.Empty;
    }

    private sealed class SiteChunkSnippetRow
    {
        public Guid SiteId { get; set; }
        public Guid ReleaseId { get; set; }
        public string PagePath { get; set; } = string.Empty;
        public string HeadingPath { get; set; } = string.Empty;
        public string ContentText { get; set; } = string.Empty;
    }
}
