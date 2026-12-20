using System.Text.Json;
using Cairn.Server.Identity;
using Cairn.Server.Projects;
using Cairn.Server.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Cairn.Server.Releases;

[ApiController, Authorize, Route("v1/projects/{scope}/software-releases")]

public sealed class SoftwareReleasesController(ReleaseCommandService commands, ReleaseQueryService queries) : ControllerBase
{
    private RequestSourceAttribution Actor => RequestSourceAttribution.FromPrincipal(User);
    private static Guid ProjectId(string scope) => TaskQueryService.ParseScope(scope)
        ?? throw new TrackingException(422, "project_required", "projectId");

    [HttpGet, EnableRateLimiting("task-read")]
    public async Task<IActionResult> List(string scope, [FromQuery] ReleaseListOptions options, CancellationToken ct)
        => Ok(await queries.ListAsync(scope, Actor.ActorId, options, ct, !Cairn.Server.Identity.McpAuthConstants.HasDeviceAuthMethod(User)));

    [HttpGet("{releaseId:guid}"), EnableRateLimiting("task-read")]
    public async Task<IActionResult> Get(string scope, Guid releaseId, string? taskCursor, CancellationToken ct)
        => Ok(await queries.GetAsync(ProjectId(scope), releaseId, Actor.ActorId, taskCursor, ct,
            !Cairn.Server.Identity.McpAuthConstants.HasDeviceAuthMethod(User)));

    [HttpGet("{releaseId:guid}/results"), EnableRateLimiting("task-read")]
    public async Task<IActionResult> Results(string scope, Guid releaseId, string? environment, string? cursor, int? limit, CancellationToken ct)
        => Ok(await queries.ResultsAsync(ProjectId(scope), releaseId, Actor.ActorId, environment, cursor, limit, ct));

    [HttpGet("{releaseId:guid}/results/{resultId:guid}"), EnableRateLimiting("task-read")]
    public async Task<IActionResult> Result(string scope, Guid releaseId, Guid resultId, CancellationToken ct)
        => Ok(await queries.ResultAsync(ProjectId(scope), releaseId, resultId, Actor.ActorId, ct));

    [HttpPost, BrowserAntiforgery, EnableRateLimiting("task-write")]
    public async Task<IActionResult> Create(string scope, [FromBody] JsonElement body, CancellationToken ct)
        => Receipt(await commands.CreateAsync(ProjectId(scope), Actor, body, ct));

    [HttpPost("{releaseId:guid}/void"), BrowserAntiforgery, EnableRateLimiting("task-write")]
    public async Task<IActionResult> Void(string scope, Guid releaseId, [FromBody] JsonElement body, CancellationToken ct)
        => Receipt(await commands.VoidReleaseAsync(ProjectId(scope), releaseId, Actor, body, ct));

    [HttpPost("{releaseId:guid}/results"), BrowserAntiforgery, EnableRateLimiting("task-write")]
    public async Task<IActionResult> Record(string scope, Guid releaseId, [FromBody] JsonElement body, CancellationToken ct)
        => Receipt(await commands.RecordResultAsync(ProjectId(scope), releaseId, Actor, body, ct));

    [HttpPost("{releaseId:guid}/results/{resultId:guid}/correct"), BrowserAntiforgery, EnableRateLimiting("task-write")]
    public async Task<IActionResult> Correct(string scope, Guid releaseId, Guid resultId, [FromBody] JsonElement body, CancellationToken ct)
        => Receipt(await commands.CorrectResultAsync(ProjectId(scope), releaseId, resultId, Actor, body, ct));

    [HttpPost("{releaseId:guid}/results/{resultId:guid}/void"), BrowserAntiforgery, EnableRateLimiting("task-write")]
    public async Task<IActionResult> VoidResult(string scope, Guid releaseId, Guid resultId, [FromBody] JsonElement body, CancellationToken ct)
        => Receipt(await commands.VoidResultAsync(ProjectId(scope), releaseId, resultId, Actor, body, ct));

    private IActionResult Receipt(ReleaseCommandResult result) => StatusCode(result.StatusCode, result);
}
