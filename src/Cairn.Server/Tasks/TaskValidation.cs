using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cairn.Server.Projects;

namespace Cairn.Server.Tasks;

internal sealed record NormalizedTag(string Tag, string TagKey);

internal sealed record TaskFields(
    string? Title, string? Description, string? DescriptionFormat, Guid? AssigneeId, DateOnly? DueDate,
    bool HasPlannedStart, DateOnly? PlannedStartDate, bool HasTags, NormalizedTag[]? Tags,
    bool HasEstimatedPoints = false, decimal? EstimatedPoints = null,
    bool HasRequirementId = false, Guid? RequirementId = null,
    bool HasAssignee = false, bool HasDueDate = false);

internal sealed record TaskMutation(
    string Kind, TaskFields? Fields, string? To, string? Note, string? NoteFormat, JsonElement? References,
    Guid[]? CreateAttachmentIds = null, TaskAttachmentPatch? Attachments = null, Guid[]? EventAttachmentIds = null,
    decimal? PointsDelta = null)
{
    public string IntentHash(Guid targetId) => TrackingWrite.IntentHash(Kind, targetId,
        new
        {
            Fields = FieldsForIntent(),
            To,
            Note,
            NoteFormat,
            PointsDelta,
            References = TaskReferenceResolver.NormalizeForIntent(References),
            CreateAttachmentIds = CreateAttachmentIds is { Length: > 0 } ? CreateAttachmentIds.Order().ToArray() : null,
            Attachments = Attachments is null || (Attachments.Add.Length == 0 && Attachments.Remove.Length == 0)
                ? null
                : new { Add = Attachments.Add.Order().ToArray(), Remove = Attachments.Remove.Order().ToArray() },
            EventAttachmentIds = EventAttachmentIds is { Length: > 0 } ? EventAttachmentIds.Order().ToArray() : null
        });

    private JsonObject? FieldsForIntent()
    {
        if (Fields is null) return null;
        var fields = (JsonObject)JsonSerializer.SerializeToNode(new
        {
            Fields.Title,
            Fields.Description,
            Fields.DescriptionFormat,
            Fields.AssigneeId,
            Fields.DueDate,
            Fields.HasPlannedStart,
            Fields.PlannedStartDate,
            Fields.HasTags,
            Tags = Fields.Tags?.Select(t => new { t.Tag, t.TagKey }).ToArray(),
            Fields.HasEstimatedPoints,
            Fields.EstimatedPoints,
            Fields.HasRequirementId,
            Fields.RequirementId
        })!;
        // Only explicit clears need a new bit in previously valid command hashes.
        if (Kind == "edit" && Fields.HasAssignee && Fields.AssigneeId is null) fields["ClearAssignee"] = true;
        if (Kind == "edit" && Fields.HasDueDate && Fields.DueDate is null) fields["ClearDueDate"] = true;
        return fields;
    }
}

internal static class TaskValidation
{
    public const int DescriptionMaxLength = 20_000;
    public const int NoteMaxLength = 10_000;
    public const int MaxTagsPerTask = 10;
    public const int MaxTagFilterCount = 5;
    public const int MaxTagLength = 32;
    public const decimal MaxPoints = 10_000m;

    private static readonly string[] FieldNames =
        ["title", "description", "descriptionFormat", "assigneeId", "dueDate", "plannedStartDate", "tags", "estimatedPoints", "requirementId"];

    public static Guid RequestId(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
            throw new TrackingException(400, "invalid_request");
        return GuidField(body, "clientRequestId");
    }

    public static TaskMutation Create(JsonElement body, Guid? defaultAssignee)
    {
        ObjectFields(body, ["clientRequestId", "references", "attachmentIds", .. FieldNames]);
        var fields = Fields(body);
        if (fields.Title is null)
            throw Invalid("title");
        DateRange(fields.PlannedStartDate, fields.DueDate);
        var attachmentIds = OptionalGuidArray(body, "attachmentIds", TaskAttachmentService.MaxAttachmentsPerTask);
        var initial = fields with
        {
            Description = fields.Description ?? string.Empty,
            DescriptionFormat = fields.DescriptionFormat ?? "markdown",
            AssigneeId = fields.HasAssignee ? fields.AssigneeId : defaultAssignee,
            HasPlannedStart = true,
            HasTags = true,
            Tags = fields.Tags ?? []
        };
        return new("create", initial, null, null, null, References(body, create: true),
            CreateAttachmentIds: attachmentIds);
    }

    public static TaskMutation Update(JsonElement body)
    {
        string kind = StringField(body, "kind");
        string[] allowed = kind switch
        {
            "edit" => ["fields", "attachments"],
            "progress" => ["note", "noteFormat", "eventAttachmentIds", "pointsDelta"],
            "transition" => ["to", "note", "noteFormat", "eventAttachmentIds"],
            "attachments" => ["attachments"],
            "references" => [],
            _ => throw Invalid("kind")
        };
        ObjectFields(body, ["clientRequestId", "kind", "references", .. allowed]);
        TaskFields? fields = null;
        string? note = null;
        string? noteFormat = null;
        string? to = null;
        TaskAttachmentPatch? attachments = null;
        Guid[]? eventAttachmentIds = null;
        decimal? pointsDelta = null;

        if (kind == "edit")
        {
            if (!body.TryGetProperty("fields", out var value))
                throw Invalid("fields");
            ObjectFields(value, FieldNames, field: "fields");
            fields = Fields(value);
            if (body.TryGetProperty("attachments", out var attValue) && attValue.ValueKind != JsonValueKind.Null)
                attachments = ParseAttachmentPatch(attValue);
        }
        else if (kind == "attachments")
        {
            if (!body.TryGetProperty("attachments", out var attValue))
                throw Invalid("attachments");
            attachments = ParseAttachmentPatch(attValue);
        }

        if (kind == "transition")
            to = StringField(body, "to");
        if (kind == "progress" || (body.TryGetProperty("note", out var n) && n.ValueKind != JsonValueKind.Null))
            note = Text(body, "note", NoteMaxLength);
        if (kind == "progress" && body.TryGetProperty("pointsDelta", out var pd) && pd.ValueKind != JsonValueKind.Null)
            pointsDelta = ParsePoints(pd, "pointsDelta", allowNegative: true, allowZero: false);
        if (kind is "progress" or "transition")
        {
            if (body.TryGetProperty("noteFormat", out var nf) && nf.ValueKind != JsonValueKind.Null)
                noteFormat = ContentFormat(nf, "noteFormat");
            else if (note is not null)
                noteFormat = "markdown";
            eventAttachmentIds = OptionalGuidArray(body, "eventAttachmentIds", TaskAttachmentService.MaxAttachmentsPerEvent);
        }

        return new(kind, fields, to, note, noteFormat, References(body, create: false),
            Attachments: attachments, EventAttachmentIds: eventAttachmentIds, PointsDelta: pointsDelta);
    }

    public static NormalizedTag NormalizeTag(string raw, string field, int statusCode = 422)
    {
        if (raw.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029' or ','))
            throw new TrackingException(statusCode, "validation_error", field);
        var display = raw.Trim().TrimStart('#').Trim();
        var key = display.Normalize(NormalizationForm.FormC).ToLowerInvariant();
        if (display.EnumerateRunes().Count() is < 1 or > MaxTagLength
            || key.EnumerateRunes().Count() is < 1 or > MaxTagLength)
            throw new TrackingException(statusCode, "validation_error", field);
        return new(display, key);
    }

    public static string[] ParseTagFilters(string? tagsQuery)
    {
        if (string.IsNullOrWhiteSpace(tagsQuery))
            return [];
        var segments = tagsQuery.Split(',');
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var segment in segments)
        {
            var normalized = NormalizeTag(segment, "tags", statusCode: 400);
            keys.Add(normalized.TagKey);
        }
        if (keys.Count > MaxTagFilterCount)
            throw new TrackingException(400, "validation_error", "tags");
        return keys.Order(StringComparer.Ordinal).ToArray();
    }

    private static TaskFields Fields(JsonElement value)
    {
        string? title = value.TryGetProperty("title", out _) ? Text(value, "title", 120, singleLine: true) : null;
        string? description = value.TryGetProperty("description", out _)
            ? Text(value, "description", DescriptionMaxLength, allowEmpty: true) : null;
        string? descriptionFormat = value.TryGetProperty("descriptionFormat", out var df) && df.ValueKind != JsonValueKind.Null
            ? ContentFormat(df, "descriptionFormat") : null;
        bool hasAssignee = value.TryGetProperty("assigneeId", out var assigneeValue);
        Guid? assignee = hasAssignee && assigneeValue.ValueKind != JsonValueKind.Null ? GuidField(value, "assigneeId") : null;
        bool hasDue = value.TryGetProperty("dueDate", out var dueValue);
        DateOnly? due = hasDue && dueValue.ValueKind != JsonValueKind.Null ? Date(value, "dueDate") : null;
        bool hasStart = value.TryGetProperty("plannedStartDate", out var startValue);
        DateOnly? start = hasStart && startValue.ValueKind != JsonValueKind.Null ? Date(value, "plannedStartDate") : null;
        bool hasTags = value.TryGetProperty("tags", out var tagsValue) && tagsValue.ValueKind != JsonValueKind.Null;
        NormalizedTag[]? tags = hasTags ? ParseTagsArray(tagsValue, "tags") : null;
        bool hasEstimatedPoints = value.TryGetProperty("estimatedPoints", out var estValue);
        decimal? estimatedPoints = hasEstimatedPoints && estValue.ValueKind != JsonValueKind.Null
            ? ParsePoints(estValue, "estimatedPoints", allowNegative: false, allowZero: true)
            : null;
        bool hasRequirementId = value.TryGetProperty("requirementId", out var reqValue);
        Guid? requirementId = hasRequirementId && reqValue.ValueKind != JsonValueKind.Null
            ? GuidField(value, "requirementId")
            : null;
        return new(title, description, descriptionFormat, assignee, due, hasStart, start, hasTags, tags,
            hasEstimatedPoints, estimatedPoints, hasRequirementId, requirementId, hasAssignee, hasDue);
    }

    public static decimal NormalizePoints(decimal value)
    {
        var rounded = decimal.Round(value, 1, MidpointRounding.AwayFromZero);
        return rounded == decimal.Truncate(rounded) ? decimal.Truncate(rounded) : rounded;
    }

    private static decimal ParsePoints(JsonElement value, string field, bool allowNegative, bool allowZero)
    {
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out var number))
            throw Invalid(field);
        if (!allowNegative && number < 0m)
            throw Invalid(field);
        if (!allowZero && number == 0m)
            throw Invalid(field);
        if (number < -MaxPoints || number > MaxPoints)
            throw Invalid(field);
        var scaled = number * 10m;
        if (decimal.Truncate(scaled) != scaled)
            throw Invalid(field);
        return NormalizePoints(number);
    }

    private static TaskAttachmentPatch ParseAttachmentPatch(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw Invalid("attachments");
        ObjectFields(value, ["add", "remove"], field: "attachments");
        var add = OptionalGuidArray(value, "add", TaskAttachmentService.MaxPatchAttachmentsTotal, errorField: "attachments");
        var remove = OptionalGuidArray(value, "remove", TaskAttachmentService.MaxPatchAttachmentsTotal, errorField: "attachments");
        if (add.Length + remove.Length > TaskAttachmentService.MaxPatchAttachmentsTotal)
            throw Invalid("attachments");
        if (add.Length > 0 && remove.Length > 0 && add.Intersect(remove).Any())
            throw Invalid("attachments");
        return new(add, remove);
    }

    private static Guid[] OptionalGuidArray(JsonElement obj, string property, int maxCount, string? errorField = null)
    {
        var field = errorField ?? property;
        if (!obj.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null)
            return [];
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > maxCount)
            throw Invalid(field);
        var result = new List<Guid>(value.GetArrayLength());
        var seen = new HashSet<Guid>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String
                || !Guid.TryParseExact(item.GetString(), "D", out var id)
                || id == Guid.Empty)
                throw Invalid(field);
            if (seen.Add(id))
                result.Add(id);
        }
        return result.ToArray();
    }

    private static NormalizedTag[] ParseTagsArray(JsonElement value, string field)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > MaxTagsPerTask)
            throw Invalid(field);
        var list = new List<NormalizedTag>(value.GetArrayLength());
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                throw Invalid(field);
            var normalized = NormalizeTag(item.GetString()!, field);
            if (seen.Add(normalized.TagKey))
                list.Add(normalized);
        }
        return list.ToArray();
    }

    private static string ContentFormat(JsonElement value, string field)
    {
        if (value.ValueKind != JsonValueKind.String)
            throw Invalid(field);
        var format = value.GetString();
        return format is "markdown" or "html" ? format : throw Invalid(field);
    }

    public static void DateRange(DateOnly? start, DateOnly? due)
    {
        if (start > due)
            throw new TrackingException(422, "invalid_date_range", "plannedStartDate");
    }

    private static DateOnly Date(JsonElement obj, string field)
    {
        var value = obj.GetProperty(field);
        if (value.ValueKind != JsonValueKind.String ||
            !DateOnly.TryParseExact(value.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            || date.Year is < 2000 or > 2100)
            throw new TrackingException(422, "invalid_date", field);
        return date;
    }

    private static string Text(JsonElement obj, string field, int maxLength, bool singleLine = false, bool allowEmpty = false)
    {
        var normalized = StringField(obj, field).Replace("\r\n", "\n").Replace('\r', '\n');
        if (normalized.Any(c => char.IsControl(c) && c is not ('\n' or '\t'))
            || singleLine && normalized.Any(c => c is '\n' or '\u2028' or '\u2029'))
            throw Invalid(field);
        normalized = normalized.Trim();
        if ((!allowEmpty && normalized.Length == 0) || normalized.EnumerateRunes().Count() > maxLength)
            throw Invalid(field);
        return normalized;
    }

    private static Guid GuidField(JsonElement obj, string field)
    {
        if (!obj.TryGetProperty(field, out var value) || value.ValueKind != JsonValueKind.String
            || !Guid.TryParseExact(value.GetString(), "D", out var id) || id == Guid.Empty)
            throw Invalid(field);
        return id;
    }

    private static string StringField(JsonElement obj, string field) =>
        obj.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : throw Invalid(field);

    private static void ObjectFields(JsonElement obj, string[] allowed, string? field = null)
    {
        if (obj.ValueKind != JsonValueKind.Object)
            throw new TrackingException(400, "invalid_request", field);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in obj.EnumerateObject())
        {
            // Source attribution comes exclusively from the credential, never the command.
            if (field is null && property.Name is "actor" or "channel" or "clientId")
                continue;
            if (!seen.Add(property.Name) || !allowed.Contains(property.Name, StringComparer.Ordinal))
                throw new TrackingException(400, "invalid_request", property.Name);
        }
    }

    private static JsonElement? References(JsonElement obj, bool create)
    {
        if (!obj.TryGetProperty("references", out var value))
            return null;
        if (value.ValueKind != JsonValueKind.Object && !(create && value.ValueKind == JsonValueKind.Array))
            throw Invalid("references");
        return value;
    }

    private static TrackingException Invalid(string field) => new(422, "validation_error", field);
}
