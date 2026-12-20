using System.Text.Json;
using Cairn.Server.Projects;

namespace Cairn.Server.Analytics;

public enum AnalyticsDefinitionKind { Report, Dashboard }
public sealed record AnalyticsDefinitionResult(JsonElement Body, string Etag, string WebUrl);
public sealed record AnalyticsWriteReceipt(int StatusCode, JsonElement Body);
public sealed record AnalyticsCardView(Guid CardId, int Position, string? Title, Guid ReportId);
public sealed record AnalyticsInlineReport(string ClientKey, Guid ReportId);

internal sealed record ReportInput(string Name, JsonElement Spec);
internal sealed record CardInput(Guid? CardId, string? Title, Guid? ReportId, string? ClientKey, ReportInput? NewReport);
internal sealed record DefinitionInput(Guid RequestId, string Name, JsonElement? Spec, CardInput[]? Cards);

internal static class AnalyticsDefinitionInput
{
    internal static DefinitionInput Parse(AnalyticsDefinitionKind kind, JsonElement body, bool creating)
    {
        var report = kind == AnalyticsDefinitionKind.Report;
        Fields(body, ["clientRequestId", "name", report ? "spec" : "cards"]);
        var requestId = Id(body, "clientRequestId") ?? throw Invalid("clientRequestId");
        var name = Label(body, "name") ?? throw Invalid("name");
        if (report) return new(requestId, name, Spec(body), null);
        if (!body.TryGetProperty("cards", out var cards) || cards.ValueKind != JsonValueKind.Array
            || cards.GetArrayLength() is < 1 or > 12) throw Invalid("cards");
        var result = new List<CardInput>(cards.GetArrayLength());
        var ids = new HashSet<Guid>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var card in cards.EnumerateArray())
        {
            Fields(card, ["title", "reportId", "clientKey", "newReport", "cardId"]);
            var cardId = Id(card, "cardId");
            if (cardId is Guid id && (creating || !ids.Add(id))) throw Invalid("cardId");
            var title = Label(card, "title");
            var reportId = Id(card, "reportId");
            var inline = card.TryGetProperty("newReport", out var definition) && definition.ValueKind != JsonValueKind.Null;
            if (inline == reportId.HasValue) throw Invalid("reportId");
            var clientKey = Text(card, "clientKey");
            ReportInput? newReport = null;
            if (inline)
            {
                if (string.IsNullOrWhiteSpace(clientKey) || clientKey.Any(char.IsControl) || !keys.Add(clientKey))
                    throw Invalid("clientKey");
                Fields(definition, ["name", "spec"]);
                newReport = new(Label(definition, "name") ?? throw Invalid("newReport.name"), Spec(definition));
            }
            else if (clientKey != null) throw Invalid("clientKey");
            result.Add(new(cardId, title, reportId, clientKey, newReport));
        }
        return new(requestId, name, null, result.ToArray());
    }

    private static JsonElement Spec(JsonElement body)
    {
        if (!body.TryGetProperty("spec", out var spec)) throw Invalid("spec");
        return AnalyticsSpecValidator.Validate(spec).Canonical;
    }

    private static Guid? Id(JsonElement body, string field)
    {
        var text = Text(body, field);
        if (text == null) return null;
        return Guid.TryParseExact(text, "D", out var id) && id != Guid.Empty ? id : throw Invalid(field);
    }

    private static string? Label(JsonElement body, string field)
    {
        var value = Text(body, field);
        if (value == null) return null;
        if (value.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029')) throw Invalid(field);
        value = value.Trim().Normalize();
        return value.Length != 0 && value.EnumerateRunes().Count() <= 120 ? value : throw Invalid(field);
    }

    private static string? Text(JsonElement body, string field)
    {
        if (!body.TryGetProperty(field, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : throw Invalid(field);
    }

    private static void Fields(JsonElement body, string[] allowed)
    {
        if (body.ValueKind != JsonValueKind.Object) throw new TrackingException(400, "invalid_request");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prop in body.EnumerateObject())
            if (!allowed.Contains(prop.Name, StringComparer.Ordinal) || !seen.Add(prop.Name))
                throw new TrackingException(400, "invalid_request", prop.Name);
    }

    private static TrackingException Invalid(string field) => new(422, "validation_error", field);
}
