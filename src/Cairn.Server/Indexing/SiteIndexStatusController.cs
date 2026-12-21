using System.Security.Claims;
using Cairn.Server.Data;
using Cairn.Server.Sites;
using Cairn.Server.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Indexing;

[ApiController]
[Route("v1/sites/{siteId:guid}/index")]
public sealed class SiteIndexStatusController(CairnDbContext db, SiteAccessService access) : ControllerBase
{


    [HttpGet]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> Get(Guid siteId, CancellationToken cancellationToken)
    {
        var userId = Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : (Guid?)null;
        var (site, role) = await access.ResolveAsync(siteId, userId, cancellationToken);
        if (site?.CurrentReleaseId is not Guid releaseId || role < WorkspaceRole.ReadOnly) return NotFound();
        // FR-01.3: the public fallback only authorizes the status query. Detailed metadata is
        // reserved for explicit internal members, not merely for any authenticated account.
        var (_, internalRole) = await access.ResolveAsync(siteId, userId, cancellationToken, includePublic: false);
        var authenticated = internalRole >= WorkspaceRole.ReadOnly;
        var projection = await db.SiteSearchProjections.AsNoTracking().SingleOrDefaultAsync(x =>
            x.SiteId == siteId && x.TargetReleaseId == releaseId, cancellationToken);
        var lexicalIndexed = projection?.LexicalState == LexicalIndexState.Complete
            && projection.LexicalReleaseId == releaseId;
        var indexed = lexicalIndexed;
        var currentPolicy = projection?.PolicyVersion == SiteSearchProjection.CurrentPolicyVersion;
        var currentLexicalPolicy = lexicalIndexed
            && projection!.LexicalPolicyVersion == SiteSearchProjection.CurrentPolicyVersion;
        var scanned = currentLexicalPolicy && projection!.SecurityScannedAt is not null;
        var highRisk = projection?.SecurityRiskLevel == ContentSecurityScanner.RiskHigh;
        var generated = projection.HasSafeMetadata(releaseId);
        var currentError = currentPolicy ? projection?.LastErrorCode : projection?.EnrichmentErrorCode ?? projection?.LexicalErrorCode;
        Response.Headers.CacheControl = "no-store";
        return Ok(new
        {
            releaseId,
            textIndexed = indexed,
            generationState = IndexWorkerPolicy.ResolveGenerationState(
                projection?.State, currentError, generated, scanned && highRisk),
            summary = authenticated && generated ? projection!.Summary : null,
            tags = IndexMetadata.VisibleTags(projection?.Tags, generated, highRisk),
            model = authenticated && generated ? projection!.Model : null,
            policyVersion = authenticated && generated ? projection!.PolicyVersion : null,
            lastErrorCode = authenticated && !generated ? currentError : null,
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
