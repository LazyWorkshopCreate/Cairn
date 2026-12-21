using System.Security.Claims;
using Cairn.Server.Data;
using Cairn.Server.Files;
using Cairn.Server.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Indexing;

[ApiController]
[Route("v1/workspaces/{workspaceId:guid}/index")]
public sealed class FileIndexStatusController(CairnDbContext db, WorkspaceAccessService access,
    FileTreeService tree) : ControllerBase
{


    [HttpGet("{**path}"), Cairn.Server.Hosting.RequiresWriteLease]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> Get(Guid workspaceId, string? path, CancellationToken cancellationToken)
    {
        var userId = Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : (Guid?)null;
        var (_, role) = await access.ResolveAsync(workspaceId, userId, cancellationToken);
        if (role < WorkspaceRole.ReadOnly) return NotFound();
        const bool authenticated = true;
        var segments = FilePath.Parse(path);
        if (segments is null) return UnprocessableEntity();
        var node = await tree.ResolveAsync(workspaceId, segments, cancellationToken);
        if (node is null || node.Kind is not (FileNodeKind.Markdown or FileNodeKind.Html)
            || node.CurrentRevisionId is null) return NotFound();
        var projection = await db.FileSearchProjections.AsNoTracking().SingleOrDefaultAsync(x =>
            x.FileNodeId == node.Id && x.TargetRevisionId == node.CurrentRevisionId, cancellationToken);
        var lexicalIndexed = projection?.LexicalState == LexicalIndexState.Complete
            && projection.LexicalRevisionId == node.CurrentRevisionId;
        var indexed = lexicalIndexed;
        var currentPolicy = projection?.PolicyVersion == DeepSeekSummaryClient.PolicyVersion;
        var currentLexicalPolicy = lexicalIndexed
            && projection!.LexicalPolicyVersion == DeepSeekSummaryClient.PolicyVersion;
        var scanned = currentLexicalPolicy && projection!.SecurityScannedAt is not null;
        var highRisk = projection?.SecurityRiskLevel == ContentSecurityScanner.RiskHigh;
        var generated = projection.HasSafeMetadata(node.CurrentRevisionId.Value);
        var currentError = currentPolicy ? projection?.LastErrorCode : projection?.EnrichmentErrorCode ?? projection?.LexicalErrorCode;
        Response.Headers.CacheControl = "no-store";
        return Ok(new
        {
            revisionId = node.CurrentRevisionId,
            textIndexed = indexed,
            generationState = IndexWorkerPolicy.ResolveGenerationState(
                projection?.State, currentError, generated, scanned && highRisk),
            summary = authenticated && generated ? projection!.Summary : null,
            tags = IndexMetadata.VisibleTags(projection?.Tags, generated, highRisk),
            model = authenticated && generated ? projection!.Model : null,
            policyVersion = authenticated && generated ? projection!.PolicyVersion : null,
            lastErrorCode = authenticated && !generated && currentError != FileSearchChunkMaintenance.NoChunksErrorCode
                ? currentError : null,
            securityScan = new
            {
                scanned,
                riskLevel = highRisk ? ContentSecurityScanner.RiskHigh : ContentSecurityScanner.RiskNone,
                categories = scanned || highRisk ? projection!.SecurityCategories : Array.Empty<string>(),
                findings = authenticated && (scanned || highRisk)
                    ? ContentSecurityAssessment.DeserializeFindings(projection!.SecurityFindingsJson)
                    : Array.Empty<SecurityFinding>(),
                scannedAt = scanned ? projection!.SecurityScannedAt : null
            }
        });
    }
}
