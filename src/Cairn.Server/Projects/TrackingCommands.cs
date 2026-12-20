using System.Security.Cryptography;
using System.Text.Json;
using Cairn.Server.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Cairn.Server.Projects;

public sealed class TrackingException(int statusCode, string error, string? field = null,
    string? message = null, object? details = null) : Exception(message ?? error)
{
    public int StatusCode { get; } = statusCode;
    public string Error { get; } = error;
    public string? Field { get; } = field;
    public object? Details { get; } = details;
}

public static class TrackingWrite
{
    public static async Task<T> ExecuteAsync<T>(CairnDbContext db, Func<CancellationToken, Task<T>> apply,
        CancellationToken ct, Func<T, CancellationToken, Task>? recordResult = null,
        int maxSerializationAttempts = SerializableRetry.DefaultMaxAttempts)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await SerializableRetry.ExecuteAsync(db, async (transaction, token) =>
                {
                    var result = await apply(token);
                    await db.SaveChangesAsync(token);
                    if (recordResult is not null)
                        await recordResult(result, token);
                    await SerializableRetry.CommitAsync(transaction, token);
                    return result;
                }, ct, maxSerializationAttempts);
            }
            catch (Exception ex) when (IsWriteRace(ex))
            {
                // A concurrent command may have committed the receipt while this transaction
                // was working. Re-enter from authorization with a clean tracking context.
                db.ChangeTracker.Clear();
                if (attempt > 0)
                    throw ex is DbUpdateConcurrencyException
                        ? new TrackingException(412, "version_conflict")
                        : new TrackingException(409, "conflict");
            }
            catch (Exception ex) when (SerializableRetry.IsSerializationFailure(ex))
            {
                db.ChangeTracker.Clear();
                throw new TrackingException(503, "temporarily_unavailable");
            }
            catch
            {
                db.ChangeTracker.Clear();
                throw;
            }
        }
    }

    private static bool IsWriteRace(Exception error) =>
        error is DbUpdateConcurrencyException or PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }
        || (error.InnerException is not null && IsWriteRace(error.InnerException));

    public static string IntentHash<T>(string operation, Guid targetId, T normalizedCommand)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            writer.WriteStringValue(operation);
            writer.WriteStringValue(targetId);
            WriteCanonical(writer, JsonSerializer.SerializeToElement(normalizedCommand));
            writer.WriteEndArray();
        }
        return Convert.ToHexStringLower(SHA256.HashData(stream.ToArray()));
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray()) WriteCanonical(writer, item);
                writer.WriteEndArray();
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }
}
