using System.Linq.Expressions;

namespace Cairn.Server.Indexing;

internal static class IndexMetadata
{
    internal sealed class Eligibility<T>
    {
        public required T Projection { get; init; }
        public bool IsSafe { get; init; }
    }

    private static readonly Expression<Func<FileSearchProjection, Eligibility<FileSearchProjection>>> FileEligibility =
        row => new Eligibility<FileSearchProjection>
        {
            Projection = row,
            IsSafe = row.IndexedRevisionId == row.TargetRevisionId && row.GeneratedRevisionId != null
                && row.PolicyVersion == DeepSeekSummaryClient.PolicyVersion && row.State == FileIndexState.Complete
                && row.SecurityScannedAt != null && row.SecurityRiskLevel == ContentSecurityScanner.RiskNone
                && (row.LastErrorCode == null || row.LastErrorCode == FileSearchChunkMaintenance.NoChunksErrorCode)
        };

    private static readonly Expression<Func<SiteSearchProjection, Eligibility<SiteSearchProjection>>> SiteEligibility =
        row => new Eligibility<SiteSearchProjection>
        {
            Projection = row,
            IsSafe = row.IndexedReleaseId == row.TargetReleaseId && row.GeneratedReleaseId != null
                && row.PolicyVersion == SiteSearchProjection.CurrentPolicyVersion && row.State == FileIndexState.Complete
                && row.SecurityScannedAt != null && row.SecurityRiskLevel == ContentSecurityScanner.RiskNone
                && row.LastErrorCode == null
        };

    private static readonly Func<FileSearchProjection, Eligibility<FileSearchProjection>> EvaluateFile = FileEligibility.Compile();
    private static readonly Func<SiteSearchProjection, Eligibility<SiteSearchProjection>> EvaluateSite = SiteEligibility.Compile();

    internal static IQueryable<Eligibility<FileSearchProjection>> WithMetadataEligibility(this IQueryable<FileSearchProjection> rows) =>
        rows.Select(FileEligibility);

    internal static IQueryable<Eligibility<SiteSearchProjection>> WithMetadataEligibility(this IQueryable<SiteSearchProjection> rows) =>
        rows.Select(SiteEligibility);

    internal static bool HasSafeMetadata(this FileSearchProjection? row, Guid currentRevision) =>
        row is not null && row.TargetRevisionId == currentRevision && EvaluateFile(row).IsSafe;

    internal static bool IsSafeFileMetadata(
        Guid targetRevisionId, Guid currentRevision, Guid? indexedRevisionId, Guid? generatedRevisionId,
        string? policyVersion, FileIndexState state, DateTimeOffset? securityScannedAt,
        string securityRiskLevel, string? lastErrorCode) =>
        targetRevisionId == currentRevision
        && indexedRevisionId == targetRevisionId
        && generatedRevisionId != null
        && policyVersion == DeepSeekSummaryClient.PolicyVersion
        && state == FileIndexState.Complete
        && securityScannedAt != null
        && securityRiskLevel == ContentSecurityScanner.RiskNone
        && (lastErrorCode == null || lastErrorCode == FileSearchChunkMaintenance.NoChunksErrorCode);

    internal static bool HasSafeMetadata(this SiteSearchProjection? row, Guid currentRelease) =>
        row is not null && row.TargetReleaseId == currentRelease && EvaluateSite(row).IsSafe;

    internal static string[] VisibleTags(string[]? tags, bool generated, bool highRisk) =>
        generated ? tags! : highRisk ? tags!.Where(ContentSecurityScanner.IsHighRiskTag).ToArray() : [];
}
