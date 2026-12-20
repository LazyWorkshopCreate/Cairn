using System.ComponentModel;
using System.Text.Json;
using Cairn.Server.Releases;
using ModelContextProtocol.Server;

namespace Cairn.Server.Mcp;

[McpServerToolType]
public sealed class ReleaseTools(ReleaseQueryService queries, ReleaseCommandService commands, McpRequestContext ctx)
{
    [McpServerTool(Name = "software_release_list", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("List registered software versions in all visible projects or a specific subtree.")]
    public async Task<object> SoftwareReleaseList(
        string scope,
        bool includeDescendants = true,
        string? component = null,
        string? version = null,
        bool includeVoided = false,
        string? cursor = null,
        int? limit = null,
        CancellationToken ct = default) =>
        await queries.ListAsync(scope, ctx.RequireAuthorizationSubject(), new(component, version, includeDescendants, includeVoided, cursor, limit), ct);

    [McpServerTool(Name = "software_release_get", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read a version, latest effective environment results and linked tasks accessible to the caller.")]
    public async Task<object> SoftwareReleaseGet(
        Guid projectId,
        Guid releaseId,
        string? taskCursor = null,
        CancellationToken ct = default) =>
        await queries.GetAsync(projectId, releaseId, ctx.RequireAuthorizationSubject(), taskCursor, ct);

    [McpServerTool(Name = "software_release_results", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Get one exact result or page the result history, including corrections and voids for an environment.")]
    public async Task<object> SoftwareReleaseResults(
        Guid projectId,
        Guid releaseId,
        Guid? resultId = null,
        string? environment = null,
        string? cursor = null,
        int? limit = null,
        CancellationToken ct = default) =>
        resultId is { } id
            ? await queries.ResultAsync(projectId, releaseId, id, ctx.RequireAuthorizationSubject(), ct)
            : await queries.ResultsAsync(projectId, releaseId, ctx.RequireAuthorizationSubject(), environment, cursor, limit, ct);

    [McpServerTool(Name = "software_release_create", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Register a component version in the project release ledger.")]
    public async Task<object> SoftwareReleaseCreate(
        Guid projectId,
        Guid clientRequestId,
        string component,
        string version,
        Guid? siteId = null,
        CancellationToken ct = default)
    {
        var body = TrackingToolJson.Command(new { clientRequestId, component, version, siteId });
        return await WriteAsync("software_release_create", projectId, new { projectId, body },
            (guard, record) => commands.CreateAsync(projectId, ctx.Source, body, ct, guard, record), ct);
    }

    [McpServerTool(Name = "software_release_void", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("Void an empty registered software version with a reason.")]
    public async Task<object> SoftwareReleaseVoid(
        Guid projectId,
        Guid releaseId,
        Guid clientRequestId,
        string reason,
        CancellationToken ct = default) =>
        await commands.VoidReleaseAsync(projectId, releaseId, ctx.Source, TrackingToolJson.Command(new { clientRequestId, reason }), ct);

    [McpServerTool(Name = "software_release_record_result", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Record an environment deployment or rollback attempt. Supply occurredAt with an explicit UTC offset.")]
    public async Task<object> SoftwareReleaseRecordResult(
        Guid projectId,
        Guid releaseId,
        Guid clientRequestId,
        string environment,
        string action,
        string outcome,
        string occurredAt,
        string? attemptKey = null,
        string? ciUrl = null,
        string? note = null,
        Guid? rollbackToReleaseId = null,
        Guid? replacesVoidId = null,
        CancellationToken ct = default)
    {
        var body = TrackingToolJson.Command(new
            { clientRequestId, environment, action, outcome, occurredAt, attemptKey, ciUrl, note, rollbackToReleaseId, replacesVoidId });
        return await WriteAsync("software_release_record_result", projectId, new { projectId, releaseId, body },
            (guard, record) => commands.RecordResultAsync(projectId, releaseId, ctx.Source, body, ct, guard, record), ct);
    }

    [McpServerTool(Name = "software_release_correct_result", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Append a correction to the current result, retaining the original environment and event time.")]
    public async Task<object> SoftwareReleaseCorrectResult(
        Guid projectId,
        Guid releaseId,
        Guid resultId,
        Guid clientRequestId,
        string correctionReason,
        string action,
        string outcome,
        string? ciUrl = null,
        string? note = null,
        Guid? rollbackToReleaseId = null,
        CancellationToken ct = default)
    {
        var body = TrackingToolJson.Command(new
            { clientRequestId, correctionReason, action, outcome, ciUrl, note, rollbackToReleaseId });
        return await WriteAsync("software_release_correct_result", projectId, new { projectId, releaseId, resultId, body },
            (guard, record) => commands.CorrectResultAsync(projectId, releaseId, resultId, ctx.Source, body, ct, guard, record), ct);
    }

    [McpServerTool(Name = "software_release_void_result", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("Void the current result of an attempt and record the reason.")]
    public async Task<object> SoftwareReleaseVoidResult(
        Guid projectId,
        Guid releaseId,
        Guid resultId,
        Guid clientRequestId,
        string reason,
        CancellationToken ct = default) =>
        await commands.VoidResultAsync(projectId, releaseId, resultId, ctx.Source, TrackingToolJson.Command(new { clientRequestId, reason }), ct);

    private async Task<object> WriteAsync(string tool, Guid projectId, object intent,
        Func<Func<CancellationToken, Task>?, Func<ReleaseCommandResult, CancellationToken, Task>?, Task<ReleaseCommandResult>> apply,
        CancellationToken ct)
    {
        return await apply(null, null);
    }
}
