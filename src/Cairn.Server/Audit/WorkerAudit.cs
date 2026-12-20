using Cairn.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Audit;

internal static class WorkerAudit
{
    public static AuditEvent Start(Guid operationId, string job, string resourceType, Guid resourceId,
        DateTimeOffset startedAt, Guid? workspaceId = null) => new()
    {
        Id = operationId,
        Channel = "worker",
        AuthMethod = "service",
        ClientId = job,
        Method = "JOB",
        Path = "/background/" + job,
        TraceId = operationId.ToString("N"),
        OccurredAt = startedAt,
        ResourceType = resourceType,
        ResourceId = resourceId,
        WorkspaceId = workspaceId,
        Action = "job",
        Outcome = "pending"
    };

    public static Task CompleteAsync(CairnDbContext db, Guid operationId, int status, string outcome,
        DateTimeOffset at, CancellationToken ct, string? reasonCode = null, int? resultCount = null) =>
        db.AuditEvents.Where(entry => entry.Id == operationId && entry.CompletedAt == null)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(entry => entry.CompletedAt, at)
                .SetProperty(entry => entry.Outcome, outcome)
                .SetProperty(entry => entry.StatusCode, status)
                .SetProperty(entry => entry.ResultCount, resultCount)
                .SetProperty(entry => entry.ReasonCode, reasonCode != null && reasonCode.Length <= 64
                    ? reasonCode : null), ct);
}
