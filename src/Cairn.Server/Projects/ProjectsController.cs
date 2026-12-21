using Cairn.Server.Audit;
using Cairn.Server.Identity;
using Cairn.Server.Sync;
using Cairn.Server.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Net.Http.Headers;

namespace Cairn.Server.Projects;

[ApiController, Authorize, Route("v1/projects")]

public sealed class ProjectsController(ProjectService projects) : ControllerBase
{
    private RequestSourceAttribution Actor => RequestSourceAttribution.FromPrincipal(User);

    [HttpGet("tree"), EnableRateLimiting("task-read")]
    public async Task<IActionResult> Tree(CancellationToken ct)
    {
        var ifNoneMatch = Request.GetTypedHeaders().IfNoneMatch;
        var response = await projects.TreeWithEtagAsync(Actor, ct, !Cairn.Server.Identity.McpAuthConstants.HasDeviceAuthMethod(User),
            includeAgentInstructions: true,
            matchesIfNoneMatch: tag =>
            {
                var candidateEtag = new EntityTagHeaderValue(tag, isWeak: true);
                return ifNoneMatch.Any(candidate =>
                    candidate.Equals(EntityTagHeaderValue.Any) || candidate.Compare(candidateEtag, useStrongComparison: false));
            });
        var etag = new EntityTagHeaderValue(response.Etag, isWeak: true);
        Response.GetTypedHeaders().ETag = etag;
        if (response.NotModified)
        {
            return StatusCode(StatusCodes.Status304NotModified);
        }

        var json = SyncPayload.SerializeJson(response.Tree!);
        AuditRequestData.RecordResultCount(HttpContext, response.Tree!.Nodes.Count(n => n.MyRole > WorkspaceRole.None));
        return Content(json, "application/json; charset=utf-8");
    }

    [HttpGet("{projectId:guid}"), EnableRateLimiting("task-read")]
    public async Task<IActionResult> Get(Guid projectId, CancellationToken ct) =>
        Ok(await projects.GetAsync(Actor, projectId, ct, !Cairn.Server.Identity.McpAuthConstants.HasDeviceAuthMethod(User),
            includeAgentInstructions: true));

    [HttpGet("linkable-resources"), EnableRateLimiting("task-read")]
    public async Task<IActionResult> LinkableResources(Guid? projectId, Guid? parentId, CancellationToken ct) =>
        Ok(await projects.LinkableResourcesAsync(Actor, projectId, parentId, ct));

    [HttpGet("/v1/tasks/from-document-targets"), EnableRateLimiting("task-read")]
    public async Task<IActionResult> DocumentTargets(Guid? workspaceId, CancellationToken ct) =>
        Ok(await projects.DocumentTargetsAsync(Actor, workspaceId, ct));

    [HttpPost, BrowserAntiforgery, EnableRateLimiting("task-write")]
    public async Task<IActionResult> Create(CreateProjectRequest request, CancellationToken ct) =>
        Result(await projects.CreateAsync(Actor, request, ct));

    [HttpPatch("{projectId:guid}"), BrowserAntiforgery, EnableRateLimiting("task-write")]
    public async Task<IActionResult> Update(Guid projectId, UpdateProjectRequest request, CancellationToken ct) =>
        Result(await projects.UpdateAsync(Actor, projectId, Request.Headers.IfMatch.ToString(), request, ct));

    [HttpPost("{projectId:guid}/archive"), BrowserAntiforgery, EnableRateLimiting("task-write")]
    public async Task<IActionResult> Archive(Guid projectId, ArchiveProjectRequest request, CancellationToken ct) =>
        Result(await projects.ArchiveAsync(Actor, projectId, Request.Headers.IfMatch.ToString(), request, ct));

    private IActionResult Result(ProjectWriteResult result) => StatusCode(result.StatusCode, result);
}
