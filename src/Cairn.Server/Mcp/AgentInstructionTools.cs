using System.ComponentModel;
using System.Text.Json;
using Cairn.Server.AgentInstructions;
using Cairn.Server.Data;
using ModelContextProtocol.Server;

namespace Cairn.Server.Mcp;

[McpServerToolType]
public sealed class AgentInstructionTools(ResourceAgentInstructionService instructions, AgentRuleTemplateService templates,
    McpRequestContext ctx)
{
    [McpServerTool(Name = "resource_agent_instructions_get", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read the resource's Markdown Agent instructions before making changes. Projects include visible ancestor rules. Direct sessions allow Admin or Owner edits; guarded delegated sessions reflect Owner-only write eligibility via canEdit."
        + CairnAccessPolicy.ReadHint)]
    public async Task<AgentInstructionDocument> Get(
        [Description("workspace, project, or site.")] string resourceKind, Guid resourceId, CancellationToken ct = default)
    {
        await ctx.RequireResourceRuleAccessAsync(resourceKind, resourceId, write: false, ct);
        var rule = await instructions.GetAsync(resourceKind, resourceId, ctx.RequireAuthorizationSubject(), browser: false, ct);
        var canEdit = rule.CanEdit && await ctx.CanEditResourceRuleAsync(resourceKind, resourceId, ct);
        ctx.RecordAuditResult(resourceKind, resourceId, WorkspaceId(resourceKind, resourceId),
            (rule.HasContent ? 1 : 0) + rule.Inherited.Length);
        return rule with { IfMatch = rule.Etag, CanEdit = canEdit };
    }

    [McpServerTool(Name = "resource_agent_instructions_set", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Replace a resource's own Agent instructions using ifMatch from the last read. Pass an empty string to clear. The resource owner may update these rules.")]
    public async Task<AgentInstructionDocument> Set(
        [Description("workspace, project, or site.")] string resourceKind, Guid resourceId,
        [Description("Required current Agent instructions ETag, including quotes.")] string? ifMatch = null,
        [Description("Required Markdown string, up to 20,000 Unicode code points.")] JsonElement? content = null,
        CancellationToken ct = default)
    {
        var actor = ctx.RequireAuthorizationSubject();
        var rawContent = AgentInstructionTextValidator.ReadJsonContent(content.GetValueOrDefault());
        var rule = await instructions.SetAsync(resourceKind, resourceId, actor, browser: false, rawContent, ifMatch, ct);
        ctx.RecordAuditResult(resourceKind, resourceId, WorkspaceId(resourceKind, resourceId));
        return rule with { IfMatch = rule.Etag };

    }

    [McpServerTool(Name = "agent_rule_template_list", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Browse enabled Agent rule templates, or provide one templateId or built-in templateKey to read the full Markdown."
        + " Template managers can include disabled templates and deleted built-in tombstones.")]
    public async Task<object> ListTemplates(string? resourceKind = null, string? category = null, string? q = null,
        int page = 1, int pageSize = 50, Guid? templateId = null, string? templateKey = null,
        bool includeContent = false, bool includeDisabled = false, bool includeDeletedBuiltIns = false,
        CancellationToken ct = default)
    {
        if (templateId.HasValue && templateKey is not null)
            throw McpToolException.Validation("Supply either templateId or templateKey.");
        if (templateId.HasValue || templateKey is not null)
        {
            var item = await templates.GetAsync(ctx.RequireAuthorizationSubject(), templateId, templateKey, ct);
            ctx.RecordAuditResult("agent-rule-template", item.Id, count: 1);
            return item;
        }

        var result = await templates.ListAsync(ctx.RequireAuthorizationSubject(), resourceKind, category, q, includeDisabled,
            includeDeletedBuiltIns, includeContent, page, pageSize, ct);
        ctx.RecordAuditResult("agent-rule-template", null, count: result.Items.Count + (result.DeletedBuiltIns?.Count ?? 0));
        return result;
    }

    [McpServerTool(Name = "agent_rule_template_save", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Create, update, reset, or restore an Agent rule template. Update/reset need templateId and ifMatch; restore needs templateKey"
        + " and the tombstone ifMatch. Create/update accept template fields, with all fields required when updating.")]
    public async Task<AgentRuleTemplateView> SaveTemplate(string action, Guid? templateId = null, string? templateKey = null,
        string? ifMatch = null, string? resourceKind = null, string? category = null, string? name = null,
        string? description = null, JsonElement? content = null, int? sortOrder = null, bool? isEnabled = null,
        CancellationToken ct = default)
    {
        var actor = ctx.RequireAuthorizationSubject();
        var input = new AgentRuleTemplateInput(resourceKind, category, name, description,
            AgentInstructionTextValidator.ReadJsonContent(content.GetValueOrDefault()), sortOrder, isEnabled);
        var result = action switch
        {
            "create" when templateId is null && templateKey is null => await templates.CreateAsync(actor, input, ct),
            "update" when templateId is { } id && templateKey is null => await templates.UpdateAsync(actor, id, ifMatch, input, ct),
            "reset" when templateId is { } id && templateKey is null => await templates.ResetAsync(actor, id, ifMatch, ct),
            "restore" when templateId is null && !string.IsNullOrEmpty(templateKey) => await templates.RestoreAsync(actor, templateKey, ifMatch, ct),
            _ => throw McpToolException.Validation("Invalid action or missing or unexpected templateId or templateKey.")
        };
        RecordTemplateWrite(result);
        return result;
    }

    [McpServerTool(Name = "agent_rule_template_delete", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("Soft-delete an Agent rule template using its current ifMatch. Requires template management permission.")]
    public async Task<object> DeleteTemplate(Guid templateId, string? ifMatch = null, CancellationToken ct = default)
    {
        var result = await templates.DeleteAsync(ctx.RequireAuthorizationSubject(), templateId, ifMatch, ct);
        RecordTemplateWrite(result);
        return new { templateId, result.Version, result.Etag };
    }

    private void RecordTemplateWrite(AgentRuleTemplateView result) =>
        ctx.RecordAuditResult("agent-rule-template", result.Id,
            reason: FormattableString.Invariant($"agent_rule_template_version_{result.Version - 1}_{result.Version}"));

    private static Guid? WorkspaceId(string kind, Guid id) => kind == AgentResourceKind.Workspace ? id : null;
}
