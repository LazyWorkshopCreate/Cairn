using System.Security.Claims;
using Cairn.Server.Data;
using Cairn.Server.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Workspaces;

[ApiController, Authorize, Route("v1/workspaces")]
public sealed class WorkspacesController(CairnDbContext db, PersonalWorkspaceService workspaces) : ControllerBase
{
    private Guid OwnerId => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct) =>
        Ok(new
        {
            defaultWorkspaceId = await db.Owners.Where(owner => owner.Id == OwnerId).Select(owner => owner.DefaultWorkspaceId).SingleAsync(ct),
            workspaces = await WorkspaceAccessService.ReadableBy(db, OwnerId).OrderBy(w => w.Name).ToArrayAsync(ct)
        });

    [HttpGet("{workspaceId:guid}")]
    public async Task<IActionResult> Get(Guid workspaceId, CancellationToken ct)
    {
        var workspace = await WorkspaceAccessService.ReadableBy(db, OwnerId).SingleOrDefaultAsync(w => w.Id == workspaceId, ct);
        if (workspace is null) return NotFound();
        Response.Headers.ETag = MetadataTag(workspace.MetadataVersion);
        return Ok(workspace);
    }

    [HttpPost, BrowserAntiforgery]
    public async Task<IActionResult> Create(WorkspaceInput input, CancellationToken ct)
    {
        var metadata = PersonalWorkspaceService.ValidateMetadata(input.Name, input.Description, input.Tags ?? []);
        if (metadata is null) return UnprocessableEntity(new { error = "invalid_workspace_metadata" });
        var workspace = await workspaces.CreateAsync(OwnerId, metadata.Name, metadata.Description, metadata.Tags, ct);
        return CreatedAtAction(nameof(Get), new { workspaceId = workspace.Id }, workspace);
    }

    [HttpPut("{workspaceId:guid}/metadata"), BrowserAntiforgery]
    public async Task<IActionResult> SetMetadata(Guid workspaceId, WorkspaceInput input, CancellationToken ct)
    {
        var target = WorkspaceAccessService.ReadableBy(db, OwnerId).Where(w => w.Id == workspaceId);
        var version = await target.Select(w => (long?)w.MetadataVersion).SingleOrDefaultAsync(ct);
        if (version is not { } current) return NotFound();
        var metadata = PersonalWorkspaceService.ValidateMetadata(input.Name, input.Description, input.Tags ?? []);
        if (metadata is null) return UnprocessableEntity(new { error = "invalid_workspace_metadata" });
        Response.Headers.ETag = MetadataTag(current);
        if (string.IsNullOrEmpty(Request.Headers.IfMatch)) return StatusCode(428);
        if (Request.Headers.IfMatch.ToString() != MetadataTag(current))
            return StatusCode(412, new { error = "revision_conflict", currentVersion = current });

        if (!await workspaces.UpdateMetadataAsync(OwnerId, workspaceId, current, metadata, ct))
        {
            var latest = await target.Select(w => (long?)w.MetadataVersion).SingleOrDefaultAsync(ct);
            if (latest is null) return NotFound();
            Response.Headers.ETag = MetadataTag(latest.Value);
            return StatusCode(412, new { error = "revision_conflict", currentVersion = latest });
        }
        Response.Headers.ETag = MetadataTag(current + 1);
        return Ok(new { id = workspaceId, metadata.Name, metadata.Description, metadata.Tags, metadataVersion = current + 1 });
    }

    private static string MetadataTag(long version) => $"\"m{version}\"";

    [HttpPut("{workspaceId:guid}/default"), BrowserAntiforgery]
    public async Task<IActionResult> SetDefault(Guid workspaceId, CancellationToken ct) =>
        await workspaces.SetDefaultAsync(OwnerId, workspaceId, ct) ? NoContent() : NotFound();

    [HttpPost("{workspaceId:guid}/archive"), BrowserAntiforgery]
    public async Task<IActionResult> Archive(Guid workspaceId, CancellationToken ct) =>
        await workspaces.ArchiveAsync(OwnerId, workspaceId, ct) ? NoContent() : Conflict();

    public sealed record WorkspaceInput(string? Name, string? Description, string[]? Tags);
}
