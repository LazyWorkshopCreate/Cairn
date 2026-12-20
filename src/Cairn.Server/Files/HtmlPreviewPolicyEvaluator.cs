using System.Text;
using Cairn.Server.Data;
using Cairn.Server.Indexing;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Files;

public sealed record HtmlPreviewPolicyEvaluation(
    Guid WorkspaceId,
    Guid NodeId,
    Guid RevisionId,
    bool IsRestricted,
    string ScanState,
    string SecurityRiskLevel,
    IReadOnlyList<string> SecurityCategories,
    IReadOnlyList<SecurityFinding> SecurityFindings,
    bool HasRelativeAssets,
    int ResolvedAssetCount,
    int UnresolvedAssetCount,
    string RecommendedChannel,
    bool ViewerAvailable,
    string? FallbackReason,
    string? RawHtml,
    IReadOnlyList<string>? DocumentPath);

public sealed class HtmlPreviewPolicyEvaluator(
    CairnDbContext db,
    FileTreeService tree,
    IImmutableBlobStore blobs,
    ViewerHostPolicy viewerHost)
{
    public const string ChannelViewerIsolated = "viewer_isolated";
    public const string ChannelSanitizedOnly = "sanitized_only";

    public async Task<HtmlPreviewPolicyEvaluation?> EvaluateAsync(
        Guid workspaceId,
        FileNode node,
        Guid? requestedRevisionId,
        CancellationToken cancellationToken)
    {
        if (node.CurrentRevisionId is null) return null;

        var targetRevisionId = requestedRevisionId ?? node.CurrentRevisionId.Value;
        var revision = await db.FileRevisions.AsNoTracking().SingleOrDefaultAsync(
            item => item.Id == targetRevisionId && item.FileNodeId == node.Id,
            cancellationToken);
        if (revision is null) return null;

        var viewerAvailable = viewerHost.Origin is not null;

        var (scanState, riskLevel, categories, findings) =
            await ResolveRevisionScanAsync(node, revision, cancellationToken);

        var documentPath = await ShareAssetScope.ResolveActivePathAsync(db, workspaceId, node, cancellationToken);
        if (documentPath is null) return null;

        if (revision.Length > HtmlInteractivePreviewAnalyzer.MaxHtmlBytes)
        {
            return new HtmlPreviewPolicyEvaluation(
                workspaceId, node.Id, revision.Id, false, scanState, riskLevel,
                categories, findings, HasRelativeAssets: false, ResolvedAssetCount: 0, UnresolvedAssetCount: 0,
                RecommendedChannel: ChannelSanitizedOnly, ViewerAvailable: viewerAvailable,
                FallbackReason: riskLevel == ContentSecurityScanner.RiskHigh ? "high_risk_content"
                    : "file_too_large",
                RawHtml: null, DocumentPath: documentPath);
        }

        byte[] bytes;
        try { bytes = await blobs.ReadAsync(revision.BlobKey, cancellationToken); }
        catch (FileNotFoundException)
        {
            return new HtmlPreviewPolicyEvaluation(
                workspaceId, node.Id, revision.Id, false, scanState, riskLevel,
                categories, findings, HasRelativeAssets: false, ResolvedAssetCount: 0, UnresolvedAssetCount: 0,
                RecommendedChannel: ChannelSanitizedOnly, ViewerAvailable: viewerAvailable,
                FallbackReason: false ? "restricted" : "scan_failed",
                RawHtml: null, DocumentPath: documentPath);
        }

        var rawHtml = Encoding.UTF8.GetString(bytes);

        // Defense-in-depth: always execute deterministic scanner even when background scan passed or has not finished.
        var deterministic = ContentSecurityScanner.ScanRaw(rawHtml, FileNodeKind.Html, isSite: false)
            .ToDeterministicAssessment();
        if (deterministic.IsHighRisk)
        {
            riskLevel = ContentSecurityScanner.RiskHigh;
            scanState = "complete";
            categories = categories.Concat(deterministic.Categories)
                .Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            findings = findings.Concat(deterministic.Findings)
                .Take(ContentSecurityScanner.MaxFindings).ToArray();
        }

        var assetCache = new Dictionary<string, HtmlAssetResolution>(StringComparer.Ordinal);
        var assetAnalysis = await HtmlInteractivePreviewAnalyzer.AnalyzeRelativeAssetsAsync(
            rawHtml,
            documentPath,
            async segments =>
            {
                var key = string.Join('/', segments);
                if (assetCache.TryGetValue(key, out var cached)) return cached;
                var assetNode = await tree.ResolveAsync(workspaceId, segments, cancellationToken);
                if (assetNode is null || assetNode.DeletedAt is not null || assetNode.CurrentRevisionId is null)
                {
                    var miss = new HtmlAssetResolution(null, false);
                    assetCache[key] = miss;
                    return miss;
                }

                var found = new HtmlAssetResolution(assetNode, false);
                assetCache[key] = found;
                return found;
            },
            cancellationToken, requireSelfContained: true);

        string recommendedChannel;
        string? fallbackReason;
        if (riskLevel == ContentSecurityScanner.RiskHigh)
        {
            recommendedChannel = ChannelSanitizedOnly;
            fallbackReason = "high_risk_content";
        }
        else if (scanState != "complete")
        {
            recommendedChannel = ChannelSanitizedOnly;
            fallbackReason = scanState == "failed" ? "scan_failed" : "scan_pending";
        }
        else if (assetAnalysis.ParseExceededLimit || assetAnalysis.AssetLimitExceeded)
        {
            recommendedChannel = ChannelSanitizedOnly;
            fallbackReason = "asset_limit_exceeded";
        }
        else if (assetAnalysis.RequiresExternalResources)
        {
            recommendedChannel = ChannelSanitizedOnly;
            fallbackReason = "external_resources";
        }
        else
        {
            recommendedChannel = viewerAvailable ? ChannelViewerIsolated : ChannelSanitizedOnly;
            fallbackReason = viewerAvailable ? null : "viewer_origin_unconfigured";
        }

        return new HtmlPreviewPolicyEvaluation(
            workspaceId,
            node.Id,
            revision.Id,
            false,
            scanState,
            riskLevel,
            categories,
            findings,
            assetAnalysis.HasRelativeAssets,
            assetAnalysis.ResolvedAssets.Count,
            assetAnalysis.UnresolvedAssetCount,
            recommendedChannel,
            viewerAvailable,
            fallbackReason,
            rawHtml,
            documentPath);
    }

    private async Task<(string ScanState, string RiskLevel, IReadOnlyList<string> Categories, IReadOnlyList<SecurityFinding> Findings)>
        ResolveRevisionScanAsync(FileNode node, FileRevision revision, CancellationToken cancellationToken)
    {
        var isCurrentRevision = node.CurrentRevisionId == revision.Id;
        var projection = isCurrentRevision
            ? await db.FileSearchProjections.AsNoTracking().SingleOrDefaultAsync(
                x => x.FileNodeId == node.Id && x.TargetRevisionId == revision.Id,
                cancellationToken)
            : null;

        var revHigh = string.Equals(revision.SecurityRiskLevel, ContentSecurityScanner.RiskHigh, StringComparison.Ordinal);
        var projHigh = projection is not null
            && string.Equals(projection.SecurityRiskLevel, ContentSecurityScanner.RiskHigh, StringComparison.Ordinal);

        if (revHigh || projHigh)
        {
            var categories = (revHigh ? revision.SecurityCategories : Array.Empty<string>())
                .Concat(projHigh ? projection!.SecurityCategories : Array.Empty<string>())
                .Distinct(StringComparer.Ordinal)
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToArray();
            var findings = ContentSecurityAssessment.DeserializeFindings(
                    revHigh ? revision.SecurityFindingsJson : projection!.SecurityFindingsJson)
                .Take(ContentSecurityScanner.MaxFindings)
                .ToArray();
            return ("complete", ContentSecurityScanner.RiskHigh, categories, findings);
        }

        var revComplete = revision.SecurityScannedAt is not null
            && string.Equals(revision.SecurityPolicyVersion, DeepSeekSummaryClient.PolicyVersion, StringComparison.Ordinal);
        var projComplete = projection is not null
            && projection.SecurityScannedAt is not null
            && string.Equals(projection.PolicyVersion, DeepSeekSummaryClient.PolicyVersion, StringComparison.Ordinal);

        if (revComplete || projComplete)
            return ("complete", ContentSecurityScanner.RiskNone, [], []);

        // Fallback check on index_runs bound strictly to (node.Id, revision.Id) for historical or race cases.
        var runs = await db.IndexRuns.AsNoTracking()
            .Where(run => run.ResourceType == "file"
                && run.ResourceId == node.Id
                && run.TargetVersionId == revision.Id)
            .OrderByDescending(run => run.FinishedAt ?? run.StartedAt)
            .ThenByDescending(run => run.Id)
            .Select(run => new
            {
                run.Outcome,
                run.ErrorCode,
                run.SecurityRiskLevel,
                run.SecurityCategories,
                run.SecurityFindingsJson
            })
            .Take(10)
            .ToListAsync(cancellationToken);

        var highRun = runs.FirstOrDefault(r =>
            string.Equals(r.SecurityRiskLevel, ContentSecurityScanner.RiskHigh, StringComparison.Ordinal));
        if (highRun is not null)
        {
            return ("complete",
                ContentSecurityScanner.RiskHigh,
                highRun.SecurityCategories,
                ContentSecurityAssessment.DeserializeFindings(highRun.SecurityFindingsJson));
        }

        if (isCurrentRevision && projection is not null)
        {
            if (projection.State == FileIndexState.Complete && projection.LastErrorCode is not null)
                return ("failed", ContentSecurityScanner.RiskNone, [], []);
            return ("pending", ContentSecurityScanner.RiskNone, [], []);
        }

        if (runs.Any(r => r.Outcome == IndexRunOutcome.Running))
            return ("pending", ContentSecurityScanner.RiskNone, [], []);
        if (runs.Any(r => r.Outcome is IndexRunOutcome.Failed or IndexRunOutcome.Interrupted))
            return ("failed", ContentSecurityScanner.RiskNone, [], []);

        return (isCurrentRevision ? "pending" : "none", ContentSecurityScanner.RiskNone, [], []);
    }
}
