using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cairn.Server.Tasks;
using ModelContextProtocol.Server;

namespace Cairn.Server.Mcp;

[McpServerToolType]
public sealed class RequirementTools(
    RequirementQueryService queries,
    RequirementCommandService commands,
    McpRequestContext ctx)
{
    [McpServerTool(Name = "requirement_list", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("List visible requirements (parent of tasks) in all projects or one project, including rolled-up child task counts and Story Points progress.")]
    public async Task<object> RequirementList(
        string scope,
        string? status = null,
        string? priority = null,
        Guid? ownerId = null,
        string? q = null,
        bool includeDescendants = true,
        int? page = null,
        int? pageSize = null,
        CancellationToken ct = default) =>
        await queries.ListAsync(scope, ctx.RequireAuthorizationSubject(),
            new(status, priority, ownerId, q, includeDescendants, page, pageSize), ct);

    [McpServerTool(Name = "requirement_get", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read requirement details, rolled-up child task progress and Story Points, visible document references, child tasks, ifMatch ETag and web link.")]
    public async Task<object> RequirementGet(
        Guid projectId,
        Guid requirementId,
        CancellationToken ct = default)
    {
        var result = TrackingToolJson.WithMatch(await queries.DetailAsync(projectId, requirementId, ctx.RequireAuthorizationSubject(), ct));
        ctx.RecordAuditResult("requirement", requirementId);
        return result;
    }

    [McpServerTool(Name = "requirement_create", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Create a requirement (parent of tasks) in one project. Tasks can be split under this requirement, while tasks themselves cannot be further nested.")]
    public async Task<object> RequirementCreate(
        Guid projectId,
        Guid clientRequestId,
        string title,
        string? description = null,
        string? descriptionFormat = null,
        [Description("draft (default), active, completed, or canceled.")] string? status = null,
        [Description("low, medium (default), high, or urgent.")] string? priority = null,
        Guid? ownerId = null,
        string? targetDate = null,
        string[]? tags = null,
        [Description("Optional document references [{ workspaceId, nodeId }].")] JsonObject[]? documentReferences = null,
        [Description("Optional staged task attachment IDs to bind as native requirement attachments (max 20, same project).")] Guid[]? attachmentIds = null,
        [Description("Requirement owners. Use an empty array for no owners, or omit to use the legacy ownerId or yourself.")] Guid[]? ownerIds = null,
        CancellationToken ct = default)
    {
        var body = TrackingToolJson.Command(new
        {
            clientRequestId,
            title,
            description,
            descriptionFormat,
            status,
            priority,
            ownerId,
            ownerIds,
            targetDate,
            tags,
            documentReferences,
            attachmentIds,
        });
        return Receipt(await commands.CreateAsync(projectId, ctx.Source, body, ct));
    }

    [McpServerTool(Name = "requirement_update", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Update requirement fields, status, priority, targetDate, tags, document references, or native attachments using its latest ETag.")]
    public async Task<object> RequirementUpdate(
        Guid projectId,
        Guid requirementId,
        string ifMatch,
        JsonElement command,
        CancellationToken ct = default)
    {
        var body = TrackingToolJson.Command(command);
        return Receipt(await commands.UpdateAsync(projectId, requirementId, ctx.Source, ifMatch, body, ct));
    }

    [McpServerTool(Name = "requirement_attach_tasks", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Batch attach same-project tasks (including closed historical tasks) to a parent requirement. Set allowReassign=true to move tasks from another requirement.")]
    public async Task<object> RequirementAttachTasks(
        Guid projectId,
        Guid requirementId,
        Guid clientRequestId,
        Guid[] taskIds,
        bool allowReassign = false,
        CancellationToken ct = default)
    {
        var body = TrackingToolJson.Command(new { clientRequestId, taskIds, allowReassign });
        return await commands.AttachTasksAsync(projectId, requirementId, ctx.Source, body, ct);
    }

    private static object Receipt(RequirementCommandResult result) =>
        new
        {
            result.ProjectId,
            result.RequirementId,
            result.AppliedVersion,
            result.Etag,
            ifMatch = result.Etag,
            result.WebUrl,
            result.AffectedTaskCount
        };
}
