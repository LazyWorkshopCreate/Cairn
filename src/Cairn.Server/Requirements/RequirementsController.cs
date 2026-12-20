using System.Text.Json;
using Cairn.Server.Identity;
using Cairn.Server.Projects;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Cairn.Server.Tasks;

[ApiController, Authorize, Route("v1/projects/{scope}/requirements")]

public sealed class RequirementsController(RequirementCommandService commands, RequirementQueryService queries) : ControllerBase
{
    private RequestSourceAttribution Actor => RequestSourceAttribution.FromPrincipal(User);
    private static Guid ProjectId(string scope) => TaskQueryService.ParseScope(scope)
        ?? throw new TrackingException(422, "project_required", "projectId");

    [HttpGet, EnableRateLimiting("task-read")]
    public async Task<IActionResult> List(string scope, [FromQuery] RequirementListOptions options, CancellationToken ct)
        => Ok(await queries.ListAsync(scope, Actor.ActorId, options, ct));

    [HttpGet("{requirementId:guid}"), EnableRateLimiting("task-read")]
    public async Task<IActionResult> Detail(string scope, Guid requirementId, CancellationToken ct)
        => Ok(await queries.DetailAsync(ProjectId(scope), requirementId, Actor.ActorId, ct));

    [HttpPost, BrowserAntiforgery, EnableRateLimiting("task-write")]
    public async Task<IActionResult> Create(string scope, [FromBody] JsonElement body, CancellationToken ct)
    {
        var result = await commands.CreateAsync(ProjectId(scope), Actor, body, ct);
        return result.Replayed
            ? Ok(Receipt(result))
            : Created($"/v1/projects/{result.ProjectId}/requirements/{result.RequirementId}", Receipt(result));
    }

    [HttpPatch("{requirementId:guid}"), BrowserAntiforgery, EnableRateLimiting("task-write")]
    public async Task<IActionResult> Update(string scope, Guid requirementId, [FromBody] JsonElement body, CancellationToken ct)
        => Ok(Receipt(await commands.UpdateAsync(ProjectId(scope), requirementId, Actor, Request.Headers.IfMatch.ToString(), body, ct)));

    [HttpPost("{requirementId:guid}/tasks/attach"), BrowserAntiforgery, EnableRateLimiting("task-write")]
    public async Task<IActionResult> AttachTasks(string scope, Guid requirementId, [FromBody] JsonElement body, CancellationToken ct)
        => Ok(Receipt(await commands.AttachTasksAsync(ProjectId(scope), requirementId, Actor, body, ct)));

    [HttpPost("{requirementId:guid}/tasks/detach"), BrowserAntiforgery, EnableRateLimiting("task-write")]
    public async Task<IActionResult> DetachTasks(string scope, Guid requirementId, [FromBody] JsonElement body, CancellationToken ct)
        => Ok(Receipt(await commands.DetachTasksAsync(ProjectId(scope), requirementId, Actor, body, ct)));

    [HttpDelete("{requirementId:guid}"), BrowserAntiforgery, EnableRateLimiting("task-write")]
    public async Task<IActionResult> Delete(string scope, Guid requirementId, CancellationToken ct)
    {
        await commands.DeleteAsync(ProjectId(scope), requirementId, Actor.ActorId, Request.Headers.IfMatch.ToString(), ct);
        return NoContent();
    }

    private static object Receipt(RequirementCommandResult result) => result.AffectedTaskCount is int count
        ? new { result.RequirementId, result.ProjectId, result.AppliedVersion, result.Etag, result.WebUrl, affectedTaskCount = count }
        : new { result.RequirementId, result.ProjectId, result.AppliedVersion, result.Etag, result.WebUrl };
}
