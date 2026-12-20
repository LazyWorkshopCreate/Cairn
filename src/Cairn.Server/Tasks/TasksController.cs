using System.Text.Json;
using Cairn.Server.Audit;
using Cairn.Server.Identity;
using Cairn.Server.Projects;
using Cairn.Server.Sync;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Net.Http.Headers;

namespace Cairn.Server.Tasks;

[ApiController, Authorize, Route("v1/projects/{scope}/tasks")]

public sealed class TasksController(TaskCommandService commands, TaskQueryService queries) : ControllerBase
{
    private RequestSourceAttribution Actor => RequestSourceAttribution.FromPrincipal(User);
    private static Guid ProjectId(string scope) => TaskQueryService.ParseScope(scope)
        ?? throw new TrackingException(422, "project_required", "projectId");

    [HttpGet, EnableRateLimiting("task-read")]
    public async Task<IActionResult> List(string scope, [FromQuery] TaskListOptions options, CancellationToken ct)
        => Ok(await queries.ListAsync(scope, Actor.ActorId, options, ct));

    [HttpGet("assignees"), EnableRateLimiting("task-read")]
    public async Task<IActionResult> Assignees(string scope, string? q, string? cursor, int? limit, CancellationToken ct)
        => Ok(await queries.PeopleAsync(scope, Actor.ActorId, false, false, q, cursor, limit, ct));

    [HttpGet("assignee-filter"), EnableRateLimiting("task-read")]
    public async Task<IActionResult> AssigneeFilter(string scope, string? q, string? cursor, int? limit,
        CancellationToken ct, bool includeDescendants = true)
        => Ok(await queries.PeopleAsync(scope, Actor.ActorId, true, includeDescendants, q, cursor, limit, ct));

    [HttpGet("tags"), EnableRateLimiting("task-read")]
    public async Task<IActionResult> Tags(string scope, string? q, int? limit,
        CancellationToken ct, bool includeDescendants = true)
        => Ok(await queries.TagsAsync(scope, Actor.ActorId, includeDescendants, q, limit, ct));

    [HttpGet("{taskId:guid}"), EnableRateLimiting("task-read")]
    public async Task<IActionResult> Detail(string scope, Guid taskId, CancellationToken ct)
        => await ConditionalReadAsync(await queries.DetailAsync(ProjectId(scope), taskId, Actor.ActorId, ct), ct);

    [HttpGet("{taskId:guid}/events"), EnableRateLimiting("task-read")]
    public async Task<IActionResult> Events(string scope, Guid taskId, long? beforeVersion, int? limit, CancellationToken ct)
        => await ConditionalReadAsync(await queries.EventsAsync(ProjectId(scope), taskId, Actor.ActorId, beforeVersion, limit, ct), ct);

    [HttpGet("{taskId:guid}/state"), EnableRateLimiting("task-read")]
    public async Task<IActionResult> State(string scope, Guid taskId, CancellationToken ct)
    {
        var projectId = ProjectId(scope);
        var state = await queries.StateAsync(projectId, taskId, Actor.ActorId, ct);
        Response.Headers.ETag = state.Etag;
        return Ok(new { taskId, projectId, state.Version });
    }

    [HttpPost, BrowserAntiforgery, EnableRateLimiting("task-write")]
    public async Task<IActionResult> Create(string scope, [FromBody] JsonElement body, CancellationToken ct)
    {
        var result = await commands.CreateAsync(ProjectId(scope), Actor, body, ct);
        return result.Replayed ? Ok(Receipt(result)) : Created($"/v1/projects/{result.ProjectId}/tasks/{result.TaskId}", Receipt(result));
    }

    [HttpPatch("{taskId:guid}/state"), BrowserAntiforgery, EnableRateLimiting("task-write")]
    public async Task<IActionResult> Update(string scope, Guid taskId, [FromBody] JsonElement body, CancellationToken ct)
        => Ok(Receipt(await commands.UpdateAsync(ProjectId(scope), taskId, Actor, Request.Headers.IfMatch.ToString(), body, ct)));

    private async Task<IActionResult> ConditionalReadAsync(object payload, CancellationToken ct)
    {
        // The response includes live ACL projections and names that can change without a task version change.
        var (json, tag) = SyncPayload.Serialize(payload);
        var etag = new EntityTagHeaderValue(tag, isWeak: true);
        Response.GetTypedHeaders().ETag = etag;
        Response.Headers.CacheControl = "private, no-store";
        if (Request.GetTypedHeaders().IfNoneMatch.Any(candidate =>
            candidate.Equals(EntityTagHeaderValue.Any) || candidate.Compare(etag, useStrongComparison: false)))
        {
            AuditRequestData.RecordResultCount(HttpContext, 0);
            return StatusCode(StatusCodes.Status304NotModified);
        }

        return Content(json, "application/json; charset=utf-8");
    }

    private static object Receipt(TaskCommandResult result) =>
        new { result.TaskId, result.ProjectId, result.AppliedVersion, result.Etag, result.WebUrl };
}
