using System.Text.Json;
using Cairn.Server.Audit;
using Cairn.Server.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Cairn.Server.Analytics;

[ApiController, Authorize, Route("v1/projects/{scope}/analytics")]

public sealed class AnalyticsController(ProjectAnalyticsQueryService query, AnalyticsDefinitionService definitions,
    ProjectAnalyticsCommandService commands) : ControllerBase
{
    private RequestSourceAttribution Actor => RequestSourceAttribution.FromPrincipal(User);

    [HttpGet("catalog"), EnableRateLimiting("task-read")]
    public async Task<IActionResult> Catalog(string scope, CancellationToken ct) => Ok(await query.CatalogAsync(scope, Actor.ActorId, ct));

    [HttpGet("templates"), EnableRateLimiting("task-read")]
    public async Task<IActionResult> Templates(string scope, CancellationToken ct) => Ok(await query.TemplatesAsync(scope, Actor.ActorId, ct));

    [HttpGet("templates/reports/{templateKey}/run"), EnableRateLimiting("analytics")]
    public async Task<IActionResult> RunReportTemplate(string scope, string templateKey, CancellationToken ct)
        => Ok(await query.RunReportTemplateAsync(scope, Actor.ActorId, templateKey, ct));

    [HttpGet("templates/dashboards/{templateKey}/run"), EnableRateLimiting("analytics")]
    public async Task<IActionResult> RunDashboardTemplate(string scope, string templateKey, CancellationToken ct)
        => Ok(await query.RunDashboardTemplateAsync(scope, Actor.ActorId, templateKey, ct));

    [HttpPost("reports/preview"), Consumes("application/json"), ReadOnlyAnalyticsEndpointMetadata, EnableRateLimiting("analytics")]
    public async Task<IActionResult> Preview(string scope, PreviewRequest input, CancellationToken ct)
        => Ok(await query.PreviewAsync(scope, Actor.ActorId, input.Spec, ct));

    [HttpPost("reports/drilldown"), Consumes("application/json"), ReadOnlyAnalyticsEndpointMetadata, EnableRateLimiting("analytics")]
    public async Task<IActionResult> Drilldown(string scope, AnalyticsDrillRequest input, CancellationToken ct)
        => Ok(await query.DrillAsync(scope, Actor.ActorId, input, ct));

    [HttpGet("reports/{id:guid}/run"), EnableRateLimiting("analytics")]
    public async Task<IActionResult> RunReport(string scope, Guid id, CancellationToken ct)
        => Ok(await query.RunReportAsync(scope, Actor.ActorId, id, ct));

    [HttpGet("dashboards/{id:guid}/run"), EnableRateLimiting("analytics")]
    public async Task<IActionResult> RunDashboard(string scope, Guid id, CancellationToken ct)
        => Ok(await query.RunDashboardAsync(scope, Actor.ActorId, id, ct));

    [HttpGet("reports"), EnableRateLimiting("task-read")]
    public async Task<IActionResult> Reports(string scope, string? q, string? cursor, int? limit, CancellationToken ct)
        => Ok(await definitions.ListAsync(scope, AnalyticsDefinitionKind.Report, Actor.ActorId, q, cursor, limit, ct));

    [HttpGet("dashboards"), EnableRateLimiting("task-read")]
    public async Task<IActionResult> Dashboards(string scope, string? q, string? cursor, int? limit, CancellationToken ct)
        => Ok(await definitions.ListAsync(scope, AnalyticsDefinitionKind.Dashboard, Actor.ActorId, q, cursor, limit, ct));

    [HttpGet("reports/{id:guid}"), EnableRateLimiting("task-read")]
    public Task<IActionResult> GetReport(string scope, Guid id, CancellationToken ct) => Definition(scope, AnalyticsDefinitionKind.Report, id, ct);

    [HttpGet("dashboards/{id:guid}"), EnableRateLimiting("task-read")]
    public Task<IActionResult> GetDashboard(string scope, Guid id, CancellationToken ct) => Definition(scope, AnalyticsDefinitionKind.Dashboard, id, ct);

    private async Task<IActionResult> Definition(string scope, AnalyticsDefinitionKind kind, Guid id, CancellationToken ct)
    {
        var result = await definitions.GetAsync(scope, kind, id, Actor.ActorId, ct);
        Response.Headers.ETag = result.Etag;
        Response.Headers.Link = $"<{result.WebUrl}>; rel=\"alternate\"; type=\"text/html\"";
        return Ok(result.Body);
    }

    [HttpPost("reports"), BrowserAntiforgery, EnableRateLimiting("task-write")]
    public async Task<IActionResult> CreateReport(string scope, [FromBody] JsonElement body, CancellationToken ct)
        => Receipt(await commands.CreateAsync(scope, AnalyticsDefinitionKind.Report, Actor, body, ct));

    [HttpPost("reports/from-template"), BrowserAntiforgery, EnableRateLimiting("task-write")]
    public async Task<IActionResult> CreateReportFromTemplate(string scope, [FromBody] JsonElement body, CancellationToken ct)
        => Receipt(await commands.CreateFromTemplateAsync(scope, AnalyticsDefinitionKind.Report, Actor, body, ct));

    [HttpPost("dashboards"), BrowserAntiforgery, EnableRateLimiting("task-write")]
    public async Task<IActionResult> CreateDashboard(string scope, [FromBody] JsonElement body, CancellationToken ct)
        => Receipt(await commands.CreateAsync(scope, AnalyticsDefinitionKind.Dashboard, Actor, body, ct));

    [HttpPost("dashboards/from-template"), BrowserAntiforgery, EnableRateLimiting("task-write")]
    public async Task<IActionResult> CreateDashboardFromTemplate(string scope, [FromBody] JsonElement body, CancellationToken ct)
        => Receipt(await commands.CreateFromTemplateAsync(scope, AnalyticsDefinitionKind.Dashboard, Actor, body, ct));

    [HttpPut("reports/{id:guid}"), BrowserAntiforgery, EnableRateLimiting("task-write")]
    public async Task<IActionResult> UpdateReport(string scope, Guid id, [FromBody] JsonElement body, CancellationToken ct)
        => Receipt(await commands.UpdateAsync(scope, AnalyticsDefinitionKind.Report, id, Actor, Request.Headers.IfMatch.ToString(), body, ct));

    [HttpPut("dashboards/{id:guid}"), BrowserAntiforgery, EnableRateLimiting("task-write")]
    public async Task<IActionResult> UpdateDashboard(string scope, Guid id, [FromBody] JsonElement body, CancellationToken ct)
        => Receipt(await commands.UpdateAsync(scope, AnalyticsDefinitionKind.Dashboard, id, Actor, Request.Headers.IfMatch.ToString(), body, ct));

    [HttpDelete("reports/{id:guid}"), BrowserAntiforgery, EnableRateLimiting("task-write")]
    public async Task<IActionResult> DeleteReport(string scope, Guid id, Guid? clientRequestId, CancellationToken ct)
        => Receipt(await commands.DeleteAsync(scope, AnalyticsDefinitionKind.Report, id, Actor, Request.Headers.IfMatch.ToString(), clientRequestId, ct));

    [HttpDelete("dashboards/{id:guid}"), BrowserAntiforgery, EnableRateLimiting("task-write")]
    public async Task<IActionResult> DeleteDashboard(string scope, Guid id, Guid? clientRequestId, CancellationToken ct)
        => Receipt(await commands.DeleteAsync(scope, AnalyticsDefinitionKind.Dashboard, id, Actor, Request.Headers.IfMatch.ToString(), clientRequestId, ct));

    private IActionResult Receipt(AnalyticsWriteReceipt result) => StatusCode(result.StatusCode, result.Body);
    public sealed record PreviewRequest(JsonElement Spec);
}
