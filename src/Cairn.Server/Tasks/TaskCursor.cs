using System.Security.Cryptography;
using System.Text.Json;
using Cairn.Server.Projects;
using Microsoft.AspNetCore.DataProtection;

namespace Cairn.Server.Tasks;

public sealed record TaskPagePosition(string Context, Guid Id, DateOnly? DueDate = null, string? Name = null,
    DateOnly? BusinessDate = null, DateTimeOffset? RegisteredAt = null, long? EntrySequence = null,
    DateOnly? WindowFrom = null, DateOnly? WindowTo = null, string? BucketStatus = null);

public sealed class TaskCursor(IDataProtectionProvider provider)
{
    private readonly IDataProtector protector = provider.CreateProtector("Knowledge.TaskTracking.Cursor.v1");

    public string Encode(TaskPagePosition position) => protector.Protect(JsonSerializer.Serialize(position));

    public TaskPagePosition? Decode(string? encoded, string context, DateOnly? businessDate = null)
    {
        if (encoded is null) return null;
        TaskPagePosition? position;
        try
        {
            if (encoded.Length > 4096) throw new TrackingException(400, "invalid_cursor", "cursor");
            position = JsonSerializer.Deserialize<TaskPagePosition>(protector.Unprotect(encoded));
        }
        catch (Exception ex) when (ex is JsonException or CryptographicException or FormatException)
        {
            throw new TrackingException(400, "invalid_cursor", "cursor");
        }
        if (position is null || position.Context != context)
            throw new TrackingException(400, "invalid_cursor", "cursor");
        if (position.BusinessDate != businessDate) throw new TrackingException(409, "cursor_expired", "cursor");
        return position;
    }
}
