using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cairn.Server.Audit;
using Cairn.Server.Diagnostics;
using Cairn.Server.Identity;
using Cairn.Server.Projects;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Cairn.Server.AgentInstructions;

[ApiController, Authorize, Route("v1/agent-rule-templates")]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed class AgentRuleTemplatesController(AgentRuleTemplateService templates) : ControllerBase
{
    private Guid Actor => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    private string IfMatch => Request.Headers.IfMatch.ToString();

    [HttpGet]
    public async Task<IActionResult> List(string? resourceKind, string? category, string? q,
        bool includeDisabled = false, bool includeDeletedBuiltIns = false, bool includeContent = false,
        int page = 1, int pageSize = 50, CancellationToken ct = default)
    {
        var result = await templates.ListAsync(Actor, resourceKind, category, q, includeDisabled, includeDeletedBuiltIns,
            includeContent, page, pageSize, ct);
        AuditRequestData.RecordResultCount(HttpContext, result.Items.Count + (result.DeletedBuiltIns?.Count ?? 0));
        return Ok(result);
    }

    [HttpGet("{templateId:guid}")]
    public async Task<IActionResult> Get(Guid templateId, CancellationToken ct)
    {
        AuditRequestData.RecordResource(HttpContext, "agent-rule-template", templateId);
        var result = await templates.GetAsync(Actor, templateId, null, ct);
        AuditRequestData.RecordResultCount(HttpContext, 1);
        Response.Headers.ETag = result.Etag;
        return Ok(result);
    }

    [HttpPost, BrowserAntiforgery, EnableRateLimiting("task-write")]
    public Task<IActionResult> Create(WriteRequest input, CancellationToken ct) =>
        Write(null, () => templates.CreateAsync(Actor, input.ToInput(), ct), 201);

    [HttpPut("{templateId:guid}"), BrowserAntiforgery, EnableRateLimiting("task-write")]
    public Task<IActionResult> Update(Guid templateId, WriteRequest input, CancellationToken ct) =>
        Write(templateId, () => templates.UpdateAsync(Actor, templateId, IfMatch, input.ToInput(), ct));

    [HttpDelete("{templateId:guid}"), BrowserAntiforgery, EnableRateLimiting("task-write")]
    public Task<IActionResult> Delete(Guid templateId, CancellationToken ct) =>
        Write(templateId, () => templates.DeleteAsync(Actor, templateId, IfMatch, ct), 204);

    [HttpPost("{templateId:guid}/reset"), BrowserAntiforgery, EnableRateLimiting("task-write")]
    public Task<IActionResult> Reset(Guid templateId, CancellationToken ct) =>
        Write(templateId, () => templates.ResetAsync(Actor, templateId, IfMatch, ct));

    [HttpPost("built-in/{templateKey}/restore"), BrowserAntiforgery, EnableRateLimiting("task-write")]
    public Task<IActionResult> Restore(string templateKey, CancellationToken ct) =>
        Write(null, () => templates.RestoreAsync(Actor, templateKey, IfMatch, ct));

    private async Task<IActionResult> Write(Guid? id, Func<Task<AgentRuleTemplateView>> apply, int status = 200)
    {
        if (id is { } templateId) AuditRequestData.RecordResource(HttpContext, "agent-rule-template", templateId);
        try
        {
            var result = await apply();
            Response.Headers.ETag = result.Etag;
            AuditRequestData.RecordResource(HttpContext, "agent-rule-template", result.Id);
            if (HttpContext.Features.Get<AuditRequestData>() is { } audit)
                audit.PolicyReasonCode = FormattableString.Invariant($"agent_rule_template_version_{result.Version - 1}_{result.Version}");
            return status switch
            {
                201 => CreatedAtAction(nameof(Get), new { templateId = result.Id }, result),
                204 => NoContent(),
                _ => Ok(result)
            };
        }
        catch (TrackingException error) when (error.Details is AgentInstructionConflict)
        {
            var conflict = (AgentInstructionConflict)error.Details;
            Response.Headers.ETag = conflict.CurrentEtag;
            return StatusCode(412, new { error = error.Error, conflict.CurrentVersion, conflict.CurrentEtag });
        }
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record WriteRequest(string? ResourceKind, string? Category, string? Name,
        string? Description, JsonElement Content, int? SortOrder, bool? IsEnabled)
    {
        internal AgentRuleTemplateInput ToInput() => new(ResourceKind, Category, Name,
            Description, AgentInstructionTextValidator.ReadJsonContent(Content), SortOrder, IsEnabled);
    }
}
