using System.Text;
using System.Text.Json;
using Cairn.Server.Projects;
using Cairn.Server.Tasks;

namespace Cairn.Server.Releases;

internal static class ReleaseValidation
{
    public static Guid RequestId(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) throw new TrackingException(400, "invalid_request");
        return Id(body, "clientRequestId") ?? throw Invalid("clientRequestId");
    }

    public static ReleaseName Name(JsonElement body)
    {
        Allowed(body, "component", "version", "siteId");
        return new(Text(body, "component", 128, singleLine: true)!, Text(body, "version", 128, singleLine: true)!, Id(body, "siteId"));
    }

    public static string Reason(JsonElement body)
    {
        Allowed(body, "reason");
        return Text(body, "reason", 1000)!;
    }

    public static NewAttempt Attempt(JsonElement body)
    {
        Allowed(body, "environment", "action", "outcome", "occurredAt", "attemptKey", "ciUrl", "note",
            "rollbackToReleaseId", "replacesVoidId");
        return new(Text(body, "environment", 64, singleLine: true)!, Timestamp(body), Text(body, "attemptKey", 256, true, true),
            Id(body, "replacesVoidId"), Facts(body));
    }

    public static AttemptCorrection Correction(JsonElement body)
    {
        Allowed(body, "correctionReason", "action", "outcome", "ciUrl", "note", "rollbackToReleaseId");
        return new(Text(body, "correctionReason", 1000)!, Facts(body));
    }

    private static AttemptFacts Facts(JsonElement body)
    {
        var action = Text(body, "action", 16)!;
        var outcome = Text(body, "outcome", 16)!;
        if (action is not ("deploy" or "rollback")) throw Invalid("action");
        if (outcome is not ("succeeded" or "failed")) throw Invalid("outcome");
        var rollbackTo = Id(body, "rollbackToReleaseId");
        var note = Text(body, "note", 1000, optional: true);
        if (action == "deploy" && rollbackTo != null) throw Invalid("rollbackToReleaseId");
        if (action == "rollback" && rollbackTo == null && note == null) throw Invalid("note");
        string? url = null;
        if (body.TryGetProperty("ciUrl", out var link) && link.ValueKind != JsonValueKind.Null)
        {
            if (link.ValueKind != JsonValueKind.String) throw Invalid("ciUrl");
            url = TrackingExternalUrl.ParseHttps(link.GetString()!, "ciUrl").AbsoluteUri;
        }
        return new(action, outcome, url, note, rollbackTo);
    }

    internal static DateTimeOffset Timestamp(JsonElement body)
    {
        if (!body.TryGetProperty("occurredAt", out var value) || value.ValueKind != JsonValueKind.String)
            throw BadTimestamp();
        var text = value.GetString()!;
        bool hasOffset = text.EndsWith('Z') ||
            text.Length >= 6 && text[^6] is '+' or '-' && text[^3] == ':';
        if (!hasOffset || !value.TryGetDateTimeOffset(out var timestamp))
            throw BadTimestamp();
        var utc = timestamp.ToUniversalTime();
        if (utc.Year < 2000) throw BadTimestamp();
        // PostgreSQL stores microseconds. Hash and compare the same precision we persist.
        return utc.AddTicks(-(utc.Ticks % 10));
    }

    private static Guid? Id(JsonElement body, string field)
    {
        if (!body.TryGetProperty(field, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String || !value.TryGetGuid(out var guid) || guid == Guid.Empty)
            throw Invalid(field);
        return guid;
    }

    private static string? Text(JsonElement body, string field, int limit, bool singleLine = false, bool optional = false)
    {
        if (!body.TryGetProperty(field, out var value) || value.ValueKind == JsonValueKind.Null)
            return optional ? null : throw Invalid(field);
        if (value.ValueKind != JsonValueKind.String) throw Invalid(field);
        var text = value.GetString()!.Replace("\r\n", "\n").Replace('\r', '\n');
        if (text.Any(c => char.IsControl(c) && c is not ('\n' or '\t'))
            || singleLine && text.Any(c => c is '\n' or '\u2028' or '\u2029')) throw Invalid(field);
        text = text.Trim().Normalize(NormalizationForm.FormC);
        if (text.Length == 0 || text.EnumerateRunes().Count() > limit) throw Invalid(field);
        return text;
    }

    private static void Allowed(JsonElement body, params string[] fields)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in body.EnumerateObject())
        {
            if (property.Name is "actor" or "channel" or "clientId") continue;
            if (!seen.Add(property.Name) || property.Name != "clientRequestId" && !fields.Contains(property.Name, StringComparer.Ordinal))
                throw new TrackingException(400, "invalid_request", property.Name);
        }
    }

    public static TrackingException Invalid(string field) => new(422, "validation_error", field);
    public static TrackingException BadTimestamp() => new(422, "invalid_occurred_at", "occurredAt");
}
