using System.Text.Json;
using Cairn.Server.Data;
using Cairn.Server.Projects;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Tasks;

public sealed record AutomationCommandResult(int StatusCode, JsonElement Payload, string? Etag = null, bool Replayed = false);

internal static class AutomationCommandReceipts
{
    public static async Task<AutomationCommandResult?> TryReplayAsync(
        CairnDbContext db,
        Guid actorId,
        Guid clientRequestId,
        string operation,
        Guid targetId,
        string intentHash,
        CancellationToken ct)
    {
        var existing = await db.AutomationCommandReceipts.AsNoTracking()
            .SingleOrDefaultAsync(r => r.ActorId == actorId && r.ClientRequestId == clientRequestId, ct);
        if (existing is null)
            return null;

        if (!string.Equals(existing.Operation, operation, StringComparison.Ordinal)
            || existing.TargetId != targetId
            || !string.Equals(existing.IntentHash, intentHash, StringComparison.Ordinal))
        {
            throw new TrackingException(409, "request_id_reused", "clientRequestId");
        }

        using var doc = JsonDocument.Parse(existing.ResponseSnapshotJson);
        var root = doc.RootElement.Clone();
        string? etag = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("etag", out var etagProp)
            && etagProp.ValueKind == JsonValueKind.String
            ? etagProp.GetString()
            : null;
        return new(existing.FirstStatusCode, root, etag, Replayed: true);
    }

    public static AutomationCommandResult Record<TPayload>(
        CairnDbContext db,
        Guid actorId,
        Guid clientRequestId,
        string operation,
        Guid targetId,
        string intentHash,
        int statusCode,
        TPayload payload,
        DateTimeOffset now,
        string? etag = null)
    {
        var json = JsonSerializer.Serialize(payload, JsonSerializerOptions.Web);
        db.AutomationCommandReceipts.Add(new AutomationCommandReceipt
        {
            ActorId = actorId,
            ClientRequestId = clientRequestId,
            Operation = operation,
            TargetId = targetId,
            IntentHash = intentHash,
            FirstStatusCode = (short)statusCode,
            ResponseSnapshotJson = json,
            CreatedAt = now
        });
        using var doc = JsonDocument.Parse(json);
        return new(statusCode, doc.RootElement.Clone(), etag, Replayed: false);
    }
}
