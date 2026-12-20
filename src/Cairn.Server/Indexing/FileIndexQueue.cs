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
                ("FileNodeId", "TargetRevisionId", "Tags", "State", "Attempts", "NextAttemptAt", "UpdatedAt")
            VALUES ({nodeId}, {revisionId}, ARRAY[]::text[], 0, 0, {dueAt}, {now})
            ON CONFLICT ("FileNodeId") DO UPDATE SET
                "TargetRevisionId" = EXCLUDED."TargetRevisionId",
                -- Keep the last searchable text and safe generated metadata as the comparison baseline.
                "GeneratedRevisionId" = CASE WHEN projection."SecurityRiskLevel" = 'none' AND projection."Model" IS NOT NULL
                    AND projection."PolicyVersion" = {DeepSeekSummaryClient.PolicyVersion}
                    AND projection."GeneratedRevisionId" <> EXCLUDED."TargetRevisionId" THEN projection."GeneratedRevisionId" END,
                "Summary" = CASE WHEN projection."SecurityRiskLevel" = 'none' AND projection."Model" IS NOT NULL
                    AND projection."PolicyVersion" = {DeepSeekSummaryClient.PolicyVersion} THEN projection."Summary" END,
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
                "LastErrorCode" = NULL, "UpdatedAt" = EXCLUDED."UpdatedAt"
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
