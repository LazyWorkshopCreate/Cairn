using System.Security.Claims;
using System.Text.Json;
using Cairn.Server.Audit;
using Cairn.Server.Diagnostics;
using Cairn.Server.Identity;
using Cairn.Server.Projects;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Cairn.Server.AgentInstructions;

[ApiController, Authorize]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed class ResourceAgentInstructionsController(ResourceAgentInstructionService instructions) : ControllerBase
{
    private Guid? Actor => Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;
    private bool Browser => !Cairn.Server.Identity.McpAuthConstants.HasDeviceAuthMethod(User);

    [HttpGet("v1/workspaces/{workspaceId:guid}/agent-instructions")]
    public Task<IActionResult> GetWorkspace(Guid workspaceId, CancellationToken ct) =>
        Get(AgentResourceKind.Workspace, workspaceId, ct);

    [HttpGet("v1/projects/{projectId:guid}/agent-instructions"), EnableRateLimiting("task-read")]
    public Task<IActionResult> GetProject(Guid projectId, CancellationToken ct) =>
        Get(AgentResourceKind.Project, projectId, ct);

    [HttpGet("v1/sites/{siteId:guid}/agent-instructions")]
    public Task<IActionResult> GetSite(Guid siteId, CancellationToken ct) =>
        Get(AgentResourceKind.Site, siteId, ct);

    [HttpPut("v1/workspaces/{workspaceId:guid}/agent-instructions"), BrowserAntiforgery, EnableRateLimiting("task-write")]
    public Task<IActionResult> SetWorkspace(Guid workspaceId, WriteRequest request, CancellationToken ct) =>
        Set(AgentResourceKind.Workspace, workspaceId, request, ct);

    [HttpPut("v1/projects/{projectId:guid}/agent-instructions"), BrowserAntiforgery, EnableRateLimiting("task-write")]
    public Task<IActionResult> SetProject(Guid projectId, WriteRequest request, CancellationToken ct) =>
        Set(AgentResourceKind.Project, projectId, request, ct);

    [HttpPut("v1/sites/{siteId:guid}/agent-instructions"), BrowserAntiforgery, EnableRateLimiting("task-write")]
    public Task<IActionResult> SetSite(Guid siteId, WriteRequest request, CancellationToken ct) =>
        Set(AgentResourceKind.Site, siteId, request, ct);

    private async Task<IActionResult> Get(string kind, Guid id, CancellationToken ct)
    {
        var document = await instructions.GetAsync(kind, id, Actor, Browser, ct);
        Response.Headers.ETag = document.Etag;
        AuditRequestData.RecordResultCount(HttpContext, (document.HasContent ? 1 : 0) + document.Inherited.Length);
        return Ok(document);
    }

    private async Task<IActionResult> Set(string kind, Guid id, WriteRequest request, CancellationToken ct)
    {
        if (Actor is not { } actor) return Unauthorized();
        try
        {
            var document = await instructions.SetAsync(kind, id, actor, Browser, AgentInstructionTextValidator.ReadJsonContent(request.Content),
                Request.Headers.IfMatch.ToString(), ct);
            Response.Headers.ETag = document.Etag;
            if (HttpContext.Features.Get<AuditRequestData>() is { } audit)
            {
                var previous = document.Changed == true ? document.Version - 1 : document.Version;
                audit.PolicyReasonCode = FormattableString.Invariant($"agent_instructions_version_{previous}_{document.Version}");
            }
            return Ok(document);
        }
        catch (TrackingException error) when (error.Details is AgentInstructionConflict)
        {
            var conflict = (AgentInstructionConflict)error.Details;
            Response.Headers.ETag = conflict.CurrentEtag;
            return StatusCode(412, new { error = error.Error, conflict.CurrentVersion, conflict.CurrentEtag });
        }
    }

    public sealed record WriteRequest
    {
        public JsonElement Content { get; init; }
    }
}
