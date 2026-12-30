using System.Security.Claims;
using Cairn.Server.Diagnostics;
using Cairn.Server.Hosting;
using Cairn.Server.Identity;
using Cairn.Server.Mcp;

namespace Cairn.Server.Audit;

internal sealed class AuditMiddleware(RequestDelegate next)
{
    internal static string SafeHistoricalPath(string path) =>
        DiagnosticSanitizer.SanitizePlainText(path.Split('?')[0], 500) ?? "/";

    internal static string? SafeClientId(string? clientId) =>
        DiagnosticSanitizer.TruncateChars(DiagnosticSanitizer.SanitizePlainText(clientId, 80), 80);

    public async Task InvokeAsync(HttpContext context, AuditJournal journal, TimeProvider clock, WriteFreeze freeze)
    {
        var request = context.Request;
        if (request.Path.StartsWithSegments("/v1/vault") || !request.Path.StartsWithSegments("/v1") && !request.Path.StartsWithSegments("/mcp")
            && !request.Path.StartsWithSegments("/share") && !request.Path.StartsWithSegments("/s")
            && !request.Path.StartsWithSegments("/p"))
        {
            await next(context);
            return;
        }

        var entry = new AuditEvent
        {
            OccurredAt = clock.GetUtcNow(),
            Method = request.Method,
            Path = DiagnosticSanitizer.TruncateChars(DiagnosticSanitizer.DescribeRoute(context), 500) ?? "/",
            TraceId = context.TraceIdentifier,
            AuthMethod = "anonymous"
        };
        var data = new AuditRequestData(entry);
        context.Features.Set(data);
        if (Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var owner))
        {
            var source = RequestSourceAttribution.FromPrincipal(context.User);
            entry.ActorUserId = owner;
            entry.AuthMethod = source.Channel;
            entry.ClientId = source.ClientId;
        }
        try
        {
            await next(context);
        }
        finally
        {
            var mcp = context.Features.Get<McpReadObservation>();
            entry.ActorUserId = data.ActorUserId ?? entry.ActorUserId;
            entry.AuthMethod = data.AuthMethod ?? entry.AuthMethod;
            entry.StatusCode = context.Response.StatusCode;
            entry.CompletedAt = clock.GetUtcNow();
            entry.ResourceId = data.ResourceId ?? mcp?.ResourceId;
            entry.ResourceType = data.ResourceType ?? mcp?.Type;
            entry.WorkspaceId = data.WorkspaceId ?? mcp?.WorkspaceId;
            entry.AccessLinkId = data.AccessLinkId;
            entry.ReasonCode = data.PolicyReasonCode;
            entry.ResultCount = data.ResultCount ?? mcp?.Count;
            if (WriteFreezeMiddleware.HasWriteLease(context)) await journal.WriteAsync(entry);
            else if (freeze.TryEnter() is { } writer)
            {
                using (writer) await journal.WriteAsync(entry);
            }
            else
            {
                // Keep the event attached to the completed response while the snapshot is running.
                // The visitor can receive the response before the journal regains a write lease.
                context.Response.OnCompleted(async () =>
                {
                    using var deferred = await freeze.EnterAfterThawAsync();
                    await journal.WriteAsync(entry);
                });
            }
        }
    }
}

internal sealed class AuditRequestData(AuditEvent entry)
{
    public AuditEvent Event { get; } = entry;
    public Guid? ResourceId { get; set; }
    public string? ResourceType { get; set; }
    public Guid? WorkspaceId { get; set; }
    public Guid? SiteId { get; set; }
    public Guid? AccessLinkId { get; set; }
    public Guid? ActorUserId { get; set; }
    public string? AuthMethod { get; set; }
    public string? ClientId { get; set; }
    public int? ResultCount { get; set; }
    public string? PolicyReasonCode { get; set; }

    public static Guid? OperationId(HttpContext context) => context.Features.Get<AuditRequestData>()?.Event.Id;

    public static void RecordSite(HttpContext context, Guid siteId)
    {
        if (context.Features.Get<AuditRequestData>() is not { } audit) return;
        audit.SiteId = siteId;
        if (audit.ResourceId is null) RecordResource(context, "site", siteId);
    }

    public static void RecordResource(HttpContext context, string type, Guid id, Guid? workspaceId = null)
    {
        if (context.Features.Get<AuditRequestData>() is not { } audit) return;
        audit.ResourceType = type;
        audit.ResourceId = id;
        audit.WorkspaceId = workspaceId;
    }

    public static void RecordResultCount(HttpContext context, int count)
    {
        if (context.Features.Get<AuditRequestData>() is { } audit) audit.ResultCount = count;
    }

    public static void RecordActor(HttpContext context, Guid actor, string method, string? clientId = null)
    {
        if (context.Features.Get<AuditRequestData>() is not { } audit) return;
        audit.ActorUserId = actor;
        audit.AuthMethod = method;
        audit.ClientId = clientId;
    }
}
