using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cairn.Server.Projects;

namespace Cairn.Server.Tasks;

internal sealed record RequirementDocRefInput(Guid WorkspaceId, Guid NodeId);

internal sealed record RequirementCreateInput(
    Guid ClientRequestId,
    string Title,
    string Description,
    string DescriptionFormat,
    string Status,
    string Priority,
    Guid[] OwnerIds,
    DateOnly? TargetDate,
    string[] Tags,
    RequirementDocRefInput[] DocumentReferences,
    Guid[] AttachmentIds)
{
    public string IntentHash(Guid projectId) => RequirementValidation.OwnerIntentHash("requirement_create", projectId, OwnerIds, new
    {
        Title,
        Description,
        DescriptionFormat,
        Status,
        Priority,
        OwnerId = OwnerIds is [var singleOwner] ? singleOwner : (Guid?)null,
        TargetDate,
        Tags,
        DocumentReferences = DocumentReferences.OrderBy(r => r.WorkspaceId).ThenBy(r => r.NodeId).ToArray()
    }, attachmentIds: AttachmentIds);
}

internal sealed record RequirementUpdateInput(
    Guid ClientRequestId,
    string? Title,
    string? Description,
    string? DescriptionFormat,
    string? Status,
    string? Priority,
    Guid[]? OwnerIds,
    bool ReplaceOwners,
    bool HasTargetDate,
    DateOnly? TargetDate,
    bool HasTags,
    string[]? Tags,
    RequirementDocRefInput[]? AddDocumentReferences,
    RequirementDocRefInput[]? RemoveDocumentReferences,
    Guid[]? AddAttachmentIds,
    Guid[]? RemoveAttachmentIds)
{
    public string IntentHash(Guid requirementId) => RequirementValidation.OwnerIntentHash("requirement_update", requirementId, OwnerIds, new
    {
        Title,
        Description,
        DescriptionFormat,
        Status,
        Priority,
        OwnerId = OwnerIds is [var singleOwner] ? singleOwner : (Guid?)null,
        HasTargetDate,
        TargetDate,
        HasTags,
        Tags,
        AddDocumentReferences = AddDocumentReferences?.OrderBy(r => r.WorkspaceId).ThenBy(r => r.NodeId).ToArray(),
        RemoveDocumentReferences = RemoveDocumentReferences?.OrderBy(r => r.WorkspaceId).ThenBy(r => r.NodeId).ToArray()
    }, includeSingleton: ReplaceOwners, attachmentEdits: (AddAttachmentIds, RemoveAttachmentIds));
}

internal sealed record RequirementTaskLinkInput(
    Guid ClientRequestId,
    Guid[] TaskIds,
    bool AllowReassign)
{
    public string IntentHash(string kind, Guid requirementId) => TrackingWrite.IntentHash(kind, requirementId, new
    {
        TaskIds = TaskIds.Order().ToArray(),
        AllowReassign
    });
}

internal static class RequirementValidation
{
    public static string OwnerIntentHash<T>(string kind, Guid target, Guid[]? owners, T fields, bool includeSingleton = false,
        Guid[]? attachmentIds = null,
        (Guid[]? Add, Guid[]? Remove)? attachmentEdits = null)
    {
        // Preserve receipts written with the legacy single-owner input and distinguish a clear from omission.
        var includeOwners = owners is not null && (owners.Length != 1 || includeSingleton);
        var hasAttachmentIds = attachmentIds is { Length: > 0 };
        var hasAttachmentEdits = attachmentEdits is { } edits
            && (edits.Add is not null || edits.Remove is not null);
        if (!includeOwners
            && !hasAttachmentIds && !hasAttachmentEdits)
            return TrackingWrite.IntentHash(kind, target, fields);
        var intent = JsonSerializer.SerializeToNode(fields)!.AsObject();
        if (includeOwners) intent["OwnerIds"] = JsonSerializer.SerializeToNode(owners);
        if (hasAttachmentIds) intent["AttachmentIds"] = JsonSerializer.SerializeToNode(attachmentIds!.Order().ToArray());
        if (attachmentEdits is { } additions)
        {
            if (additions.Add is not null)
                intent["AddAttachmentIds"] = JsonSerializer.SerializeToNode(additions.Add.Order().ToArray());
            if (additions.Remove is not null)
                intent["RemoveAttachmentIds"] = JsonSerializer.SerializeToNode(additions.Remove.Order().ToArray());
        }
        return TrackingWrite.IntentHash(kind, target, intent);
    }

    public const int TitleMaxLength = 160;
    public const int DescriptionMaxLength = 20_000;
    public const int MaxTags = 10;
    public const int MaxDocRefs = 20;
    public const int MaxAttachmentsPerRequirement = 20;
    public const int MaxBatchTasks = 100;

    public static readonly string[] AllowedStatuses = ["draft", "active", "completed", "canceled"];
    public static readonly string[] AllowedPriorities = ["low", "medium", "high", "urgent"];

    public static bool IsValidStatus(string? status) =>
        status is not null && AllowedStatuses.Contains(status, StringComparer.Ordinal);

    public static bool IsValidPriority(string? priority) =>
        priority is not null && AllowedPriorities.Contains(priority, StringComparer.Ordinal);

    public static bool IsClosedStatus(string status) => status is "completed" or "canceled";

    public static RequirementCreateInput ParseCreate(JsonElement body, Guid actorId)
    {
        ObjectFields(body, [
            "clientRequestId", "title", "description", "descriptionFormat",
            "status", "priority", "ownerId", "ownerIds", "targetDate", "tags", "documentReferences",
            "attachmentIds"
        ]);
        var requestId = GuidField(body, "clientRequestId");
        var title = Text(body, "title", TitleMaxLength, singleLine: true);
        var description = body.TryGetProperty("description", out var descProp) && descProp.ValueKind != JsonValueKind.Null
            ? Text(body, "description", DescriptionMaxLength, allowEmpty: true)
            : string.Empty;
        var descriptionFormat = body.TryGetProperty("descriptionFormat", out var df) && df.ValueKind != JsonValueKind.Null
            ? Format(df, "descriptionFormat")
            : "markdown";
        var status = body.TryGetProperty("status", out var st) && st.ValueKind != JsonValueKind.Null
            ? StatusField(st, "status")
            : "draft";
        var priority = body.TryGetProperty("priority", out var pr) && pr.ValueKind != JsonValueKind.Null
            ? PriorityField(pr, "priority")
            : "medium";
        var ownerIds = ParseOwners(body) ?? [actorId];
        DateOnly? targetDate = body.TryGetProperty("targetDate", out var td) && td.ValueKind != JsonValueKind.Null
            ? Date(body, "targetDate")
            : null;
        var tags = body.TryGetProperty("tags", out var tg) && tg.ValueKind != JsonValueKind.Null
            ? ParseTags(tg, "tags")
            : [];
        var docRefs = body.TryGetProperty("documentReferences", out var refs) && refs.ValueKind != JsonValueKind.Null
            ? ParseDocRefs(refs, "documentReferences")
            : [];
        var attachmentIds = body.TryGetProperty("attachmentIds", out var att) && att.ValueKind != JsonValueKind.Null
            ? ParseAttachmentIds(att, "attachmentIds")
            : [];
        return new(requestId, title, description, descriptionFormat, status, priority, ownerIds, targetDate, tags, docRefs,
            attachmentIds);
    }

    public static RequirementUpdateInput ParseUpdate(JsonElement body)
    {
        ObjectFields(body, [
            "clientRequestId", "title", "description", "descriptionFormat",
            "status", "priority", "ownerId", "ownerIds", "targetDate", "tags",
            "addDocumentReferences", "removeDocumentReferences", "addAttachmentIds", "removeAttachmentIds",
        ]);
        var requestId = GuidField(body, "clientRequestId");
        string? title = body.TryGetProperty("title", out _) ? Text(body, "title", TitleMaxLength, singleLine: true) : null;
        string? description = body.TryGetProperty("description", out _) ? Text(body, "description", DescriptionMaxLength, allowEmpty: true) : null;
        string? descriptionFormat = body.TryGetProperty("descriptionFormat", out var df) && df.ValueKind != JsonValueKind.Null
            ? Format(df, "descriptionFormat") : null;
        string? status = body.TryGetProperty("status", out var st) && st.ValueKind != JsonValueKind.Null
            ? StatusField(st, "status") : null;
        string? priority = body.TryGetProperty("priority", out var pr) && pr.ValueKind != JsonValueKind.Null
            ? PriorityField(pr, "priority") : null;
        var ownerIds = ParseOwners(body);
        var hasTargetDate = body.TryGetProperty("targetDate", out var td);
        DateOnly? targetDate = hasTargetDate && td.ValueKind != JsonValueKind.Null ? Date(body, "targetDate") : null;
        var hasTags = body.TryGetProperty("tags", out var tg) && tg.ValueKind != JsonValueKind.Null;
        string[]? tags = hasTags ? ParseTags(tg, "tags") : null;
        RequirementDocRefInput[]? addRefs = body.TryGetProperty("addDocumentReferences", out var ar) && ar.ValueKind != JsonValueKind.Null
            ? ParseDocRefs(ar, "addDocumentReferences") : null;
        RequirementDocRefInput[]? removeRefs = body.TryGetProperty("removeDocumentReferences", out var rr) && rr.ValueKind != JsonValueKind.Null
            ? ParseDocRefs(rr, "removeDocumentReferences") : null;
        Guid[]? addAttachmentIds = body.TryGetProperty("addAttachmentIds", out var aa) && aa.ValueKind != JsonValueKind.Null
            ? ParseAttachmentIds(aa, "addAttachmentIds") : null;
        Guid[]? removeAttachmentIds = body.TryGetProperty("removeAttachmentIds", out var ra) && ra.ValueKind != JsonValueKind.Null
            ? ParseAttachmentIds(ra, "removeAttachmentIds") : null;
        return new(requestId, title, description, descriptionFormat, status, priority, ownerIds, body.TryGetProperty("ownerIds", out _),
            hasTargetDate, targetDate, hasTags, tags, addRefs, removeRefs,
            addAttachmentIds, removeAttachmentIds);
    }

    private static Guid[]? ParseOwners(JsonElement body)
    {
        var hasLegacyOwner = body.TryGetProperty("ownerId", out var legacy);
        if (!body.TryGetProperty("ownerIds", out var values))
            return hasLegacyOwner && legacy.ValueKind != JsonValueKind.Null ? [GuidField(body, "ownerId")] : null;
        if (hasLegacyOwner || values.ValueKind != JsonValueKind.Array)
            throw Invalid("ownerIds");
        var ids = new HashSet<Guid>();
        foreach (var item in values.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || !Guid.TryParseExact(item.GetString(), "D", out var id) || id == Guid.Empty)
                throw Invalid("ownerIds");
            ids.Add(id);
        }
        return ids.Order().ToArray();
    }

    public static RequirementTaskLinkInput ParseTaskLinks(JsonElement body, bool allowReassignField)
    {
        var allowed = allowReassignField
            ? new[] { "clientRequestId", "taskIds", "allowReassign" }
            : new[] { "clientRequestId", "taskIds" };
        ObjectFields(body, allowed);
        var requestId = GuidField(body, "clientRequestId");
        if (!body.TryGetProperty("taskIds", out var arr) || arr.ValueKind != JsonValueKind.Array
            || arr.GetArrayLength() is < 1 or > MaxBatchTasks)
            throw Invalid("taskIds");
        var ids = new List<Guid>(arr.GetArrayLength());
        var seen = new HashSet<Guid>();
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String
                || !Guid.TryParseExact(item.GetString(), "D", out var id)
                || id == Guid.Empty)
                throw Invalid("taskIds");
            if (seen.Add(id))
                ids.Add(id);
        }
        var allowReassign = false;
        if (allowReassignField && body.TryGetProperty("allowReassign", out var ar))
        {
            if (ar.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw Invalid("allowReassign");
            allowReassign = ar.GetBoolean();
        }
        return new(requestId, ids.ToArray(), allowReassign);
    }

    private static string[] ParseTags(JsonElement arr, string field)
    {
        if (arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() > MaxTags)
            throw Invalid(field);
        var list = new List<string>(arr.GetArrayLength());
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                throw Invalid(field);
            var normalized = TaskValidation.NormalizeTag(item.GetString()!, field);
            if (seen.Add(normalized.TagKey))
                list.Add(normalized.Tag);
        }
        return list.ToArray();
    }

    private static RequirementDocRefInput[] ParseDocRefs(JsonElement arr, string field)
    {
        if (arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() > MaxDocRefs)
            throw Invalid(field);
        var list = new List<RequirementDocRefInput>(arr.GetArrayLength());
        var seen = new HashSet<(Guid, Guid)>();
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                throw Invalid(field);
            ObjectFields(item, ["workspaceId", "nodeId"], field);
            var wsId = GuidField(item, "workspaceId");
            var nodeId = GuidField(item, "nodeId");
            if (seen.Add((wsId, nodeId)))
                list.Add(new(wsId, nodeId));
        }
        return list.ToArray();
    }

    private static Guid[] ParseAttachmentIds(JsonElement arr, string field)
    {
        if (arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() > MaxAttachmentsPerRequirement)
            throw Invalid(field);
        var list = new List<Guid>(arr.GetArrayLength());
        var seen = new HashSet<Guid>();
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String
                || !Guid.TryParseExact(item.GetString(), "D", out var id) || id == Guid.Empty)
                throw Invalid(field);
            if (seen.Add(id))
                list.Add(id);
        }
        return list.ToArray();
    }

    private static string StatusField(JsonElement value, string field)
    {
        if (value.ValueKind != JsonValueKind.String) throw Invalid(field);
        var s = value.GetString();
        return IsValidStatus(s) ? s! : throw Invalid(field);
    }

    private static string PriorityField(JsonElement value, string field)
    {
        if (value.ValueKind != JsonValueKind.String) throw Invalid(field);
        var p = value.GetString();
        return IsValidPriority(p) ? p! : throw Invalid(field);
    }

    private static string Format(JsonElement value, string field)
    {
        if (value.ValueKind != JsonValueKind.String) throw Invalid(field);
        var f = value.GetString();
        return f is "markdown" or "html" ? f : throw Invalid(field);
    }

    private static DateOnly Date(JsonElement obj, string field)
    {
        var value = obj.GetProperty(field);
        if (value.ValueKind != JsonValueKind.String
            || !DateOnly.TryParseExact(value.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            || date.Year is < 2000 or > 2100)
            throw new TrackingException(422, "invalid_date", field);
        return date;
    }

    private static string Text(JsonElement obj, string field, int maxLength, bool singleLine = false, bool allowEmpty = false)
    {
        if (!obj.TryGetProperty(field, out var v) || v.ValueKind != JsonValueKind.String)
            throw Invalid(field);
        var normalized = v.GetString()!.Replace("\r\n", "\n").Replace('\r', '\n');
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

    private static void ObjectFields(JsonElement obj, string[] allowed, string? field = null)
    {
        if (obj.ValueKind != JsonValueKind.Object)
            throw new TrackingException(400, "invalid_request", field);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in obj.EnumerateObject())
        {
            if (!seen.Add(property.Name) || !allowed.Contains(property.Name, StringComparer.Ordinal))
                throw new TrackingException(400, "invalid_request", property.Name);
        }
    }

    private static TrackingException Invalid(string field) => new(422, "validation_error", field);
}
