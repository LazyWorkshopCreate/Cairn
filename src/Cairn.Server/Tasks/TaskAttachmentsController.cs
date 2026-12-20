using System.Text;
using Cairn.Server.Files;
using Cairn.Server.Identity;
using Cairn.Server.Projects;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Cairn.Server.Tasks;

[ApiController, Authorize, Route("v1/projects/{projectId:guid}/tasks/attachments")]

public sealed class TaskAttachmentsController(TaskAttachmentService attachments) : ControllerBase
{
    private RequestSourceAttribution Actor => RequestSourceAttribution.FromPrincipal(User);

    [HttpPost, BrowserAntiforgery, RequestSizeLimit(128L * 1024 * 1024), EnableRateLimiting("task-write")]
    public async Task<IActionResult> Upload(Guid projectId, [FromQuery] string? fileName, CancellationToken ct)
    {
        try
        {
            var view = await attachments.StageUploadAsync(
                projectId, Actor.ActorId, fileName, Request.ContentType, Request.ContentLength, Request.Body, ct);
            return Created(view.ContentPath, view);
        }
        catch (TrackingException ex) when (ex.StatusCode == StatusCodes.Status429TooManyRequests
            && ex.Error == "upload_staging_busy")
        {
            Response.Headers.RetryAfter = "5";
            throw;
        }
    }

    [HttpDelete("{attachmentId:guid}"), BrowserAntiforgery, EnableRateLimiting("task-write")]
    public async Task<IActionResult> DeleteStaged(Guid projectId, Guid attachmentId, CancellationToken ct)
    {
        await attachments.DeleteStagedAsync(projectId, attachmentId, Actor.ActorId, ct);
        return NoContent();
    }

    [HttpGet("{attachmentId:guid}"), EnableRateLimiting("task-read")]
    public async Task<ActionResult<TaskAttachmentView>> Read(Guid projectId, Guid attachmentId, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        return await attachments.ReadAsync(projectId, attachmentId, Actor.ActorId, ct);
    }

    [HttpGet("{attachmentId:guid}/content"), EnableRateLimiting("task-read")]
    public async Task<IActionResult> Content(Guid projectId, Guid attachmentId, [FromQuery] bool download = false,
        CancellationToken ct = default)
    {
        var content = await attachments.OpenContentAsync(projectId, attachmentId, Actor.ActorId, download, ct);
        Response.Headers.CacheControl = "no-store";
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers.AcceptRanges = "bytes";
        Response.Headers.ContentSecurityPolicy = content.AllowInline ? PreviewResponsePolicy.Media : PreviewResponsePolicy.Download;
        if (!content.AllowInline)
            return File(content.Stream, content.ContentType, fileDownloadName: content.FileName, enableRangeProcessing: true);
        return File(content.Stream, content.ContentType, enableRangeProcessing: true);
    }

    [HttpGet("{attachmentId:guid}/preview"), EnableRateLimiting("task-read")]
    public async Task<IActionResult> Preview(Guid projectId, Guid attachmentId, [FromQuery] string? theme = "light",
        [FromQuery] string? wide = null, CancellationToken ct = default)
    {
        var wideLayout = wide is "1" or "true" or "True";
        var preview = await attachments.RenderPreviewAsync(projectId, attachmentId, Actor.ActorId, theme, ct, wideLayout);
        Response.Headers.CacheControl = "no-store";
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers.ContentSecurityPolicy = preview.IsHtml
            ? PreviewHtmlBuilder.StandaloneAttachmentHttpCsp
            : PreviewResponsePolicy.Download;
        return Content(preview.Body, preview.ContentType, Encoding.UTF8);
    }
}
