using Cairn.Server.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Cairn.Server.Tasks;

[ApiController]
[Authorize]
public sealed class ProjectWorkflowsController(ProjectWorkflowService workflows) : ControllerBase
{
    private RequestSourceAttribution Actor => RequestSourceAttribution.FromPrincipal(User);

    [HttpGet("v1/admin/workflow-presets")]
    public IActionResult Presets() => Ok(new { items = ProjectWorkflowPresets.All });

    [HttpGet("v1/projects/{projectId:guid}/workflow")]
    public async Task<IActionResult> Get(Guid projectId, CancellationToken ct)
    {
        var view = await workflows.GetAsync(projectId, ct);
        Response.Headers.ETag = view.Etag;
        return Ok(view);
    }

    [HttpPost("v1/projects/{projectId:guid}/workflow/validate")]
    [BrowserAntiforgery]
    public async Task<IActionResult> Validate(Guid projectId, [FromBody] ValidateProjectWorkflowRequest request, CancellationToken ct)
        => Ok(await workflows.ValidateAsync(projectId, request, ct));

    [HttpPut("v1/projects/{projectId:guid}/workflow")]
    [BrowserAntiforgery]
    [EnableRateLimiting("admin-write")]
    public async Task<IActionResult> Set(Guid projectId, [FromBody] SetProjectWorkflowRequest request, CancellationToken ct)
    {
        var result = await workflows.SetAsync(Actor, projectId, Request.Headers.IfMatch.ToString(), request, ct);
        if (result.Etag is not null) Response.Headers.ETag = result.Etag;
        return StatusCode(result.StatusCode, result.Payload);
    }

    [HttpPatch("v1/projects/{projectId:guid}/workflow/transitions")]
    [BrowserAntiforgery]
    [EnableRateLimiting("admin-write")]
    public async Task<IActionResult> PatchTransitions(
        Guid projectId, [FromBody] PatchProjectWorkflowTransitionsRequest request, CancellationToken ct)
    {
        var result = await workflows.PatchTransitionsAsync(Actor, projectId, Request.Headers.IfMatch.ToString(), request, ct);
        if (result.Etag is not null) Response.Headers.ETag = result.Etag;
        return StatusCode(result.StatusCode, result.Payload);
    }
}
