using System.ComponentModel;
using System.Text.Json.Nodes;
using Cairn.Server.Projects;
using Cairn.Server.Tasks;
using ModelContextProtocol.Server;

namespace Cairn.Server.Mcp;

[McpServerToolType]
public sealed class TaskTools(TaskQueryService queries, TaskCommandService commands, McpRequestContext ctx)
{
    [McpServerTool(Name = "task_list", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("List visible tasks in all projects or one project. Select list (cursor or page/pageSize), gantt (groupBy task or assignee) or status presentation. Supports tags filter (1..5 comma-separated AND tags). Dates use YYYY-MM-DD.")]
    public async Task<object> TaskList(
        string scope,
        bool mineOnly = false,
        bool includeDescendants = true,
        string? presentation = null,
        string? q = null,
        string? status = null,
        bool overdue = false,
        Guid? assigneeId = null,
        bool needsReassignment = false,
        string? from = null,
        string? to = null,
        string? bucketStatus = null,
        string? cursor = null,
        int? limit = null,
        [Description("Optional tag filter: single tag or comma-separated 1..5 tags matched by AND intersection.")] string? tags = null,
        [Description("Optional 1-based page number for standard page pagination (list presentation only; mutually exclusive with cursor/limit).")] int? page = null,
        [Description("Optional page size (1..100, default 20) when page is specified.")] int? pageSize = null,
        [Description("Gantt grouping mode: task (default) or assignee (gantt presentation only).")] string? groupBy = null,
        [Description("Optional parent requirement GUID filter.")] Guid? requirementId = null,
        [Description("When true, return only tasks without a parent requirement (mutually exclusive with requirementId).")] bool ungrouped = false,
        CancellationToken ct = default) =>
        await queries.ListAsync(scope, ctx.RequireAuthorizationSubject(), new(status, q, assigneeId, mineOnly, includeDescendants,
            overdue, needsReassignment, cursor, limit, presentation, from, to, bucketStatus,
            tags, page, pageSize, groupBy, requirementId, ungrouped), ct);

    [McpServerTool(Name = "task_tags", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("List frequently used task tags within all visible projects or one project scope, ordered by usage count.")]
    public async Task<object> TaskTags(
        string scope,
        bool includeDescendants = true,
        string? q = null,
        int? limit = null,
        CancellationToken ct = default) =>
        await queries.TagsAsync(scope, ctx.RequireAuthorizationSubject(), includeDescendants, q, limit, ct);

    [McpServerTool(Name = "task_assignees", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("List the eligible task owner entry for a project, including with a read-only token.")]
    public async Task<object> TaskAssignees(
        Guid projectId,
        string? q = null,
        string? cursor = null,
        int? limit = null,
        CancellationToken ct = default) =>
        await queries.PeopleAsync(projectId.ToString("D"), ctx.RequireAuthorizationSubject(), false, false, q, cursor, limit, ct);

    [McpServerTool(Name = "task_get", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read current task state, story points (estimatedPoints, spentPoints, remainingPoints), descriptionFormat, cancelReasonFormat, tags, active attachments (relative contentPath/previewPath), allowed actions, visible references, ifMatch and web link.")]
    public async Task<object> TaskGet(
        Guid projectId,
        Guid taskId,
        CancellationToken ct = default)
    {
        var result = TrackingToolJson.WithMatch(await queries.DetailAsync(projectId, taskId, ctx.RequireAuthorizationSubject(), ct));
        ctx.RecordAuditResult("task", taskId);
        return result;
    }

    [McpServerTool(Name = "task_history", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Page through task changes, including immutable pointsDelta on progress entries (positive spend or negative reversal), noteFormat, acting user, eventAttachments, added/removed attachment metadata, and references visible to the caller today.")]
    public async Task<object> TaskHistory(
        Guid projectId,
        Guid taskId,
        long? beforeVersion = null,
        int? limit = null,
        CancellationToken ct = default)
    {
        var result = await queries.EventsAsync(projectId, taskId, ctx.RequireAuthorizationSubject(), beforeVersion, limit, ct);
        ctx.RecordAuditResult("task", taskId);
        return result;
    }

    [McpServerTool(Name = "task_create", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Create a task in one project. Dates are optional and use YYYY-MM-DD. Set unassigned to leave the assignee blank, or omit both assigneeId and unassigned to assign yourself. Supports estimatedPoints, markdown/html, tags, staged attachments, and references.")]
    public async Task<object> TaskCreate(
        Guid projectId,
        Guid clientRequestId,
        string title,
        string? dueDate = null,
        string? description = null,
        [Description("Description format: markdown (default) or html.")] string? descriptionFormat = null,
        Guid? assigneeId = null,
        string? plannedStartDate = null,
        [Description("Optional estimated Story Points (0..10000, at most 1 decimal place).")] decimal? estimatedPoints = null,
        [Description("Optional parent requirement GUID in the same project (strict 2-level hierarchy: requirement -> task).")] Guid? requirementId = null,
        [Description("Optional task tags (up to 10 tags, 1..32 runes each; leading # stripped and case-insensitively deduplicated).")] string[]? tags = null,
        [Description("Optional staged attachment GUIDs uploaded in the same project to bind atomically (up to 20).")] Guid[]? attachmentIds = null,
        [Description("Document, Git or release references. Set kind to document (workspaceId, nodeId), git (repositoryUrl from git remote get-url origin — HTTPS or standard git@host:group/repo.git / ssh://git@host/group/repo.git, auto-normalized to HTTPS; and 40/64-char commit), or release (releaseId, optional resultId).")] JsonObject[]? references = null,
        [Description("Leave the task unassigned. Cannot be combined with assigneeId.")] bool unassigned = false,
        CancellationToken ct = default)
    {
        if (unassigned && assigneeId.HasValue)
            throw new TrackingException(422, "validation_error", "assigneeId");
        var body = TrackingToolJson.Command(new
        {
            clientRequestId,
            title,
            description,
            descriptionFormat,
            assigneeId,
            plannedStartDate,
            dueDate,
            estimatedPoints,
            requirementId,
            tags,
            attachmentIds,
            references
        }, unassigned ? "assigneeId" : null);
        return Receipt(await commands.CreateAsync(projectId, ctx.Source, body, ct));
    }

    [McpServerTool(Name = "task_update", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Apply one task command using the preceding task_get or list ETag. Preserve the request ID for retries.")]
    public async Task<object> TaskUpdate(
        Guid projectId,
        Guid taskId,
        string ifMatch,
        [Description("PATCH command with clientRequestId and kind: edit (fields incl. estimatedPoints/descriptionFormat/tags, optional attachments.add/remove), progress (required note, optional pointsDelta non-zero -10000..10000 <=1 decimal for immutable spend or negative reversal without going below 0 total, optional noteFormat/eventAttachmentIds), transition (to, optional note/noteFormat/eventAttachmentIds), attachments (attachments.add/remove on open tasks), or references (references.add/remove).")] JsonObject command,
        CancellationToken ct = default)
    {
        var body = TrackingToolJson.Command(command);
        return Receipt(await commands.UpdateAsync(projectId, taskId, ctx.Source, ifMatch, body, ct));
    }

    private static object Receipt(TaskCommandResult result) =>
        new { result.ProjectId, result.TaskId, result.AppliedVersion, result.Etag, ifMatch = result.Etag, result.WebUrl };
}
