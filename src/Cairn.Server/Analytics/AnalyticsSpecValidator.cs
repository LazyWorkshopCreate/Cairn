using System.Globalization;
using System.Text;
using System.Text.Json;
using Cairn.Server.Tasks;
using Cairn.Server.Projects;

namespace Cairn.Server.Analytics;

public sealed record AnalyticsDimension(string Field, string? Grain);
public sealed record AnalyticsFilter(string Field, string Op, string[] Values);
public sealed record AnalyticsRange(DateOnly From, DateOnly To);
public sealed record AnalyticsWindow(string Kind, int Count, DateOnly? From = null, DateOnly? To = null);

public sealed record AnalyticsSpec(string Source, string Metric, AnalyticsDimension[] GroupBy, AnalyticsFilter[] Filters,
    AnalyticsWindow? Window, string Presentation, JsonElement Canonical)
{
    public bool IsRatio => Metric == "deploymentSuccessRate";
    public bool IsSum => Metric is "estimatedPoints" or "spentPoints" or "remainingPoints" or "consumedPoints";

    public AnalyticsRange? ResolveRange(DateOnly businessDate)
    {
        if (Window == null) return null;
        var monday = AnalyticsSpecValidator.WeekStart(businessDate);
        return Window.Kind switch
        {
            "lastNDays" => new(businessDate.AddDays(1 - Window.Count), businessDate),
            "nextNDays" => new(businessDate, businessDate.AddDays(Window.Count - 1)),
            "lastCompleteWeeks" => new(monday.AddDays(-7 * Window.Count), monday.AddDays(-1)),
            _ => new(Window.From!.Value, Window.To!.Value)
        };
    }
}

public static class AnalyticsSpecValidator
{
    public static AnalyticsSpec Validate(JsonElement spec)
    {
        CheckObject(spec, "spec", "schemaVersion", "source", "metric", "groupBy", "filters", "timeRange", "presentation");
        if (!spec.TryGetProperty("schemaVersion", out var schema) || schema.ValueKind != JsonValueKind.Number ||
            !schema.TryGetInt32(out var v) || v != 1) throw Bad("schemaVersion");
        var source = Text(spec, "source");
        var metric = Text(spec, "metric");
        if (!AnalyticsCatalog.Metrics.Any(m => m.Source == source)) throw Bad("source");
        var definition = AnalyticsCatalog.Metrics.SingleOrDefault(m => m.Source == source && m.Name == metric)
            ?? throw new TrackingException(422, "validation_error", "metric", source == "tasksCurrent"
                ? "仅支持当前任务数、当前逾期数及工作量点数指标，无法还原历史时点的状态或逾期数。"
                : "请选择目录中该数据源支持的指标。");
        var groups = Array(spec, "groupBy", 2).Select(value =>
        {
            if (value.ValueKind == JsonValueKind.Object) CheckObject(value, "groupBy", "field", "grain");
            var field = value.ValueKind == JsonValueKind.String ? value.GetString()! : Text(value, "field");
            string? grain = value.ValueKind == JsonValueKind.Object && value.TryGetProperty("grain", out _) ? Text(value, "grain") : null;
            if (!definition.GroupFields.Contains(field) || (field == definition.DateField
                ? grain is not ("day" or "week") : grain != null)) throw Bad("groupBy");
            return new AnalyticsDimension(field, grain);
        }).ToArray();
        if (groups.DistinctBy(x => x.Field).Count() != groups.Length) throw Bad("groupBy");
        var filters = Array(spec, "filters", 8).Select(filter => ParseFilter(filter, definition))
            .OrderBy(f => f.Field, StringComparer.Ordinal).ThenBy(f => f.Op, StringComparer.Ordinal)
            .ThenBy(f => string.Join('\0', f.Values), StringComparer.Ordinal).ToArray();
        var presentation = Text(spec, "presentation");
        bool hasDate = groups.Any(g => g.Grain != null);
        var window = spec.TryGetProperty("timeRange", out var range) ? Window(range, source) : null;
        if ((presentation == "line" || hasDate) && window == null)
            throw new TrackingException(422, "time_range_required", "timeRange");
        if (presentation switch
        {
            "number" => groups.Length != 0,
            "bar" => groups.Length != 1 || hasDate,
            "line" => !hasDate,
            "table" => false,
            _ => true
        }) throw Bad("presentation");

        var normalized = new Dictionary<string, object?>
        {
            ["schemaVersion"] = 1, ["source"] = source, ["metric"] = metric, ["presentation"] = presentation,
            ["groupBy"] = groups.Select(g => g.Grain == null ? (object)new { field = g.Field } : new { field = g.Field, grain = g.Grain }),
            ["filters"] = filters.Select(f => f.Op == "eq" ? (object)new { field = f.Field, op = f.Op, value = f.Values[0] }
                : new { field = f.Field, op = f.Op, values = f.Values })
        };
        if (window != null) normalized["timeRange"] = window.Kind == "from/to"
            ? new { from = window.From, to = window.To } : new Dictionary<string, int> { [window.Kind] = window.Count };
        return new(source, metric, groups, filters, window, presentation, JsonSerializer.SerializeToElement(normalized));
    }

    private static AnalyticsFilter ParseFilter(JsonElement filter, AnalyticsCatalog.Metric metric)
    {
        CheckObject(filter, "filters", "field", "op", "value", "values");
        var field = Text(filter, "field");
        if (!metric.FilterFields.Contains(field)) throw Bad("filters");
        var op = Text(filter, "op");
        string[] values;
        if (op == "eq" && filter.TryGetProperty("value", out var value) && !filter.TryGetProperty("values", out _))
            values = [Normalize(field, value)];
        else if (op == "in" && filter.TryGetProperty("values", out _) && !filter.TryGetProperty("value", out _))
        {
            values = Array(filter, "values", 50).Select(x => Normalize(field, x)).Distinct().Order(StringComparer.Ordinal).ToArray();
            if (values.Length == 0) throw Bad("values");
        }
        else throw Bad("filters");
        if (metric.Name == "deploymentSuccessRate" && field == "action" && (op != "eq" || values[0] != "deploy"))
            throw Bad("filters");
        return new(field, op, values);
    }

    internal static string Normalize(string field, JsonElement value, bool week = false)
    {
        if (value.ValueKind != JsonValueKind.String) throw Bad(field);
        string text = value.GetString()!;
        if (field == "assigneeId" && text == UnassignedKey) return text;
        if (field is "projectId" or "assigneeId" or "actorId") return Guid.TryParseExact(text, "D", out var id) && id != Guid.Empty
            ? id.ToString("D") : throw Bad(field);
        if (field is "dueDate" or "registeredAt" or "occurredAt" or "recordedAt") return Iso(Date(text, field, week));
        if (field == "status" && !ProjectWorkflowValidator.IsValidStatusKey(text)
            || field == "action" && text is not ("deploy" or "rollback")
            || field == "outcome" && text is not ("succeeded" or "failed")) throw Bad(field);
        if (field is "component" or "environment" or "version")
        {
            if (text.Any(char.IsControl)) throw Bad(field);
            text = text.Trim().Normalize(NormalizationForm.FormC);
            if (text.Length == 0 || text.EnumerateRunes().Count() > (field == "environment" ? 64 : 128)) throw Bad(field);
            if (field != "version") text = text.ToLowerInvariant();
        }
        return text;
    }

    private static AnalyticsWindow Window(JsonElement value, string source)
    {
        CheckObject(value, "timeRange", "from", "to", "lastNDays", "nextNDays", "lastCompleteWeeks");
        var props = value.EnumerateObject().ToArray();
        if (props.Length == 2 && value.TryGetProperty("from", out _) && value.TryGetProperty("to", out _))
        {
            var from = Date(Text(value, "from"), "timeRange");
            var to = Date(Text(value, "to"), "timeRange");
            if (to.DayNumber - from.DayNumber is < 0 or >= 366) throw Bad("timeRange");
            return new("from/to", 0, from, to);
        }
        if (props.Length != 1 || props[0].Name is not ("lastNDays" or "nextNDays" or "lastCompleteWeeks")
            || props[0].Value.ValueKind != JsonValueKind.Number || !props[0].Value.TryGetInt32(out var count)
            || count < 1 || count > (props[0].Name == "lastCompleteWeeks" ? 52 : 366)
            || props[0].Name == "nextNDays" && source != "tasksCurrent") throw Bad("timeRange");
        return new(props[0].Name, count);
    }

    internal static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static readonly DateOnly Earliest = new(2000, 1, 1);
    private static readonly DateOnly Latest = new(2100, 12, 31);

    internal const string UnassignedKey = "unassigned";

    internal static bool IsUnassignedDrillKey(string field, JsonElement value) =>
        field == "assigneeId" && value.ValueKind == JsonValueKind.String && value.GetString() == UnassignedKey;

    internal static void CheckDrillKeyValue(string field, JsonElement value)
    {
        if (!IsUnassignedDrillKey(field, value))
            _ = Normalize(field, value, week: value.ValueKind == JsonValueKind.String && value.GetString() == Iso(WeekStart(Earliest)));
    }

    internal static DateOnly Date(string text, string field, bool week = false) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            && date >= (week ? WeekStart(Earliest) : Earliest) && date <= Latest
            && (!week || date.DayOfWeek == DayOfWeek.Monday) ? date : throw Bad(field);

    internal static DateOnly WeekStart(DateOnly date) => date.AddDays(-(((int)date.DayOfWeek + 6) % 7));
    internal static TrackingException Bad(string field) => new(422, "validation_error", field);

    private static JsonElement[] Array(JsonElement obj, string field, int max)
    {
        if (!obj.TryGetProperty(field, out var a)) return [];
        if (a.ValueKind != JsonValueKind.Array || a.GetArrayLength() > max) throw Bad(field);
        return a.EnumerateArray().ToArray();
    }

    private static string Text(JsonElement obj, string name) => obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : throw Bad(name);

    internal static void CheckObject(JsonElement element, string field, params string[] allowed)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (element.ValueKind != JsonValueKind.Object || element.EnumerateObject().Any(p =>
            !allowed.Contains(p.Name, StringComparer.Ordinal) || !seen.Add(p.Name))) throw Bad(field);
    }
}
