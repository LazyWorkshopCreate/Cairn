using Cairn.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Indexing;

public static class SiteIndexQueue
{
    public static async Task EnqueueAsync(CairnDbContext db, Guid siteId, Guid releaseId,
        DateTimeOffset now, TimeSpan quietPeriod, CancellationToken cancellationToken)
    {
        var dueAt = now.Add(quietPeriod);
        FormattableString command = $"""
            INSERT INTO site_search_projections AS projection
                ("SiteId", "TargetReleaseId", "Tags", "State", "Attempts", "NextAttemptAt",
                 "LexicalState", "LexicalAttempts", "LexicalNextAttemptAt",
                 "EnrichmentState", "EnrichmentAttempts", "EnrichmentNextAttemptAt",
                 "UpdatedAt")
            VALUES ({siteId}, {releaseId}, ARRAY[]::text[], 0, 0, {dueAt},
                0, 0, {dueAt},
                0, 0, {dueAt},
                {now})
            ON CONFLICT ("SiteId") DO UPDATE SET
                "TargetReleaseId" = EXCLUDED."TargetReleaseId",
                -- Keep the last searchable text, full content hash, and safe generated metadata intact across PolicyVersion changes.
                "GeneratedReleaseId" = CASE WHEN projection."SecurityRiskLevel" = 'none' AND projection."Model" IS NOT NULL
                    AND projection."SecurityScannedAt" IS NOT NULL AND projection."LastErrorCode" IS NULL
                    AND projection."GeneratedReleaseId" <> EXCLUDED."TargetReleaseId" THEN projection."GeneratedReleaseId" END,
                "Summary" = CASE WHEN projection."SecurityRiskLevel" = 'none' AND projection."Model" IS NOT NULL
                    THEN projection."Summary" END,
                "Model" = CASE WHEN projection."SecurityRiskLevel" = 'none' THEN projection."Model" END,
                "SystemFingerprint" = CASE WHEN projection."SecurityRiskLevel" = 'none' THEN projection."SystemFingerprint" END,
                "Tags" = CASE WHEN projection."TargetReleaseId" = EXCLUDED."TargetReleaseId"
                    OR projection."SecurityRiskLevel" = 'none' THEN projection."Tags" ELSE ARRAY[]::text[] END,
                "SecurityScannedAt" = NULL,
                "SecurityRiskLevel" = CASE WHEN projection."TargetReleaseId" = EXCLUDED."TargetReleaseId"
                    THEN projection."SecurityRiskLevel" ELSE 'none' END,
                "SecurityCategories" = CASE WHEN projection."TargetReleaseId" = EXCLUDED."TargetReleaseId"
                    THEN projection."SecurityCategories" ELSE ARRAY[]::text[] END,
                "SecurityFindingsJson" = CASE WHEN projection."TargetReleaseId" = EXCLUDED."TargetReleaseId"
                    THEN projection."SecurityFindingsJson" END,
                "State" = 0, "LeaseId" = NULL, "LeaseUntil" = NULL,
                "Attempts" = 0, "NextAttemptAt" = EXCLUDED."NextAttemptAt",
                "LastErrorCode" = NULL, "NeedsBackfill" = false,
                "LexicalState" = 0, "LexicalLeaseId" = NULL, "LexicalLeaseUntil" = NULL,
                "LexicalPolicyVersion" = NULL,
                "LexicalAttempts" = 0, "LexicalNextAttemptAt" = EXCLUDED."LexicalNextAttemptAt",
                "LexicalErrorCode" = NULL,
                "EnrichmentState" = 0, "EnrichmentLeaseId" = NULL, "EnrichmentLeaseUntil" = NULL,
                "EnrichmentAttempts" = 0, "EnrichmentNextAttemptAt" = EXCLUDED."EnrichmentNextAttemptAt",
                "EnrichmentErrorCode" = NULL,
                "UpdatedAt" = EXCLUDED."UpdatedAt"
            WHERE (projection."TargetReleaseId" = EXCLUDED."TargetReleaseId" AND projection."State" = 2
                AND projection."IndexedReleaseId" = EXCLUDED."TargetReleaseId" AND projection."ExtractedText" IS NOT NULL
                AND projection."GeneratedReleaseId" = EXCLUDED."TargetReleaseId" AND btrim(projection."Summary") <> ''
                AND projection."PolicyVersion" = {SiteSearchProjection.CurrentPolicyVersion}
                AND projection."SecurityScannedAt" IS NOT NULL AND projection."SecurityRiskLevel" = 'none'
                AND projection."LastErrorCode" IS NULL) IS NOT TRUE
            """;
        await db.Database.ExecuteSqlInterpolatedAsync(command, cancellationToken);
        // Read the release verdict after the upsert has acquired the projection lock. A worker
        // that committed a verdict while the restore was waiting must be visible to this statement.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE site_search_projections AS projection SET
                "SecurityRiskLevel" = release."SecurityRiskLevel",
                "SecurityCategories" = release."SecurityCategories",
                "SecurityFindingsJson" = release."SecurityFindingsJson",
                "Tags" = release."SecurityTags",
                "GeneratedReleaseId" = NULL, "Summary" = NULL, "Model" = NULL, "SystemFingerprint" = NULL
            FROM site_releases AS release
            WHERE release."SiteId" = {siteId} AND release."Id" = {releaseId}
                AND release."SecurityRiskLevel" = {ContentSecurityScanner.RiskHigh}
                AND projection."SiteId" = release."SiteId" AND projection."TargetReleaseId" = release."Id"
                AND projection."State" = 0
            """, cancellationToken);
    }
}
