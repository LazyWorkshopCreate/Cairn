using Cairn.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Indexing;

public static class FileIndexQueue
{
    public static async Task EnqueueAsync(CairnDbContext db, Guid nodeId, Guid revisionId,
        DateTimeOffset now, TimeSpan quietPeriod, CancellationToken cancellationToken)
    {
        var dueAt = now.Add(quietPeriod);
        FormattableString command = $"""
            INSERT INTO file_search_projections AS projection
                ("FileNodeId", "TargetRevisionId", "Tags", "State", "Attempts", "NextAttemptAt",
                 "LexicalState", "LexicalAttempts", "LexicalNextAttemptAt",
                 "EnrichmentState", "EnrichmentAttempts", "EnrichmentNextAttemptAt",
                 "UpdatedAt")
            VALUES ({nodeId}, {revisionId}, ARRAY[]::text[], 0, 0, {dueAt},
                0, 0, {dueAt},
                0, 0, {dueAt},
                {now})
            ON CONFLICT ("FileNodeId") DO UPDATE SET
                "TargetRevisionId" = EXCLUDED."TargetRevisionId",
                -- Keep the last searchable text, full content hash, and safe generated metadata intact across PolicyVersion changes.
                "GeneratedRevisionId" = CASE WHEN projection."SecurityRiskLevel" = 'none' AND projection."Model" IS NOT NULL
                    AND projection."SecurityScannedAt" IS NOT NULL AND projection."LastErrorCode" IS NULL
                    AND projection."GeneratedRevisionId" <> EXCLUDED."TargetRevisionId" THEN projection."GeneratedRevisionId" END,
                "Summary" = CASE WHEN projection."SecurityRiskLevel" = 'none' AND projection."Model" IS NOT NULL
                    THEN projection."Summary" END,
                "Model" = CASE WHEN projection."SecurityRiskLevel" = 'none' THEN projection."Model" END,
                "SystemFingerprint" = CASE WHEN projection."SecurityRiskLevel" = 'none' THEN projection."SystemFingerprint" END,
                "Tags" = CASE WHEN projection."TargetRevisionId" = EXCLUDED."TargetRevisionId"
                    OR projection."SecurityRiskLevel" = 'none' THEN projection."Tags" ELSE ARRAY[]::text[] END,
                "SecurityScannedAt" = NULL,
                "SecurityRiskLevel" = CASE WHEN projection."TargetRevisionId" = EXCLUDED."TargetRevisionId"
                    THEN projection."SecurityRiskLevel" ELSE 'none' END,
                "SecurityCategories" = CASE WHEN projection."TargetRevisionId" = EXCLUDED."TargetRevisionId"
                    THEN projection."SecurityCategories" ELSE ARRAY[]::text[] END,
                "SecurityFindingsJson" = CASE WHEN projection."TargetRevisionId" = EXCLUDED."TargetRevisionId"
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
            WHERE (projection."TargetRevisionId" = EXCLUDED."TargetRevisionId" AND projection."State" = 2
                AND projection."IndexedRevisionId" = EXCLUDED."TargetRevisionId" AND projection."ExtractedText" IS NOT NULL
                AND projection."GeneratedRevisionId" = EXCLUDED."TargetRevisionId" AND btrim(projection."Summary") <> ''
                AND projection."PolicyVersion" = {DeepSeekSummaryClient.PolicyVersion}
                AND projection."SecurityScannedAt" IS NOT NULL AND projection."SecurityRiskLevel" = 'none'
                AND projection."LastErrorCode" IS NULL) IS NOT TRUE
            """;
        await db.Database.ExecuteSqlInterpolatedAsync(command, cancellationToken);
    }
}
