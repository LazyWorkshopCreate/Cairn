using System.Security.Cryptography;
using System.Text.Json;
using Cairn.Server.Projects;

namespace Cairn.Server.Tasks;

internal sealed record TaskReferenceInput(string Kind, Guid? WorkspaceId = null, Guid? NodeId = null,
    string? RepositoryUrl = null, string? Commit = null, string? Path = null, int? LineStart = null,
    int? LineEnd = null, string? Permalink = null, Guid? ReleaseId = null, Guid? ResultId = null)
{
    internal string IdentityKey()
    {
        // Only the stable identity fields take part. In particular, different provider permalinks
        // can refer to the same immutable Git file and lines.
        object?[] tuple = Kind switch
        {
            "document" => [WorkspaceId, NodeId],
            "git" => [RepositoryUrl, Commit, Path, LineStart, LineEnd],
            "release" => [ReleaseId, ResultId],
            _ => throw Invalid("kind")
        };
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(tuple)));
    }

    internal static TaskReferenceInput Parse(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) throw Invalid("references.add");
        var kind = Text(item, "kind") ?? throw Invalid("kind");
        string[] allowed = kind switch
        {
            "document" => ["kind", "workspaceId", "nodeId"],
            "release" => ["kind", "releaseId", "resultId"],
            "git" => ["kind", "repositoryUrl", "commit", "path", "lineStart", "lineEnd", "permalink"],
            _ => throw Invalid("kind")
        };
        CheckFields(item, allowed);
        if (kind == "document")
            return new(kind, WorkspaceId: Id(item, "workspaceId"), NodeId: Id(item, "nodeId"));
        if (kind == "release")
            return new(kind, ReleaseId: Id(item, "releaseId"), ResultId: Id(item, "resultId", optional: true));

        var rawRepo = Text(item, "repositoryUrl") ?? throw Invalid("repositoryUrl");
        var repo = TrackingExternalUrl.Repository(rawRepo, "repositoryUrl");
        var commit = Text(item, "commit");
        if (commit is not { Length: 40 or 64 } || !commit.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f'))
            throw Invalid("commit");
        var path = Text(item, "path");
        if (path != null && (path.Contains('\\') || path.Any(char.IsControl)
            || path.Split('/').Any(segment => segment is "" or "." or ".."))) throw Invalid("path");
        var start = LineNumber(item, "lineStart");
        var end = LineNumber(item, "lineEnd");
        if (start.HasValue && path == null) throw Invalid("lineStart");
        if (end.HasValue && (start == null || end < start)) throw Invalid("lineEnd");
        var permalink = Text(item, "permalink");
        if (permalink != null) permalink = TrackingExternalUrl.Permalink(permalink, repo, commit, "permalink");
        return new(kind, RepositoryUrl: repo, Commit: commit, Path: path,
            LineStart: start, LineEnd: end, Permalink: permalink);
    }

    internal static void CheckFields(JsonElement item, string[] allowed)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in item.EnumerateObject())
            if (!allowed.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name))
                throw Invalid("references");
    }

    private static Guid? Id(JsonElement item, string field, bool optional = false)
    {
        var text = Text(item, field);
        if (optional && text == null) return null;
        if (!Guid.TryParseExact(text, "D", out var id) || id == Guid.Empty) throw Invalid(field);
        return id;
    }

    private static int? LineNumber(JsonElement item, string field)
    {
        if (!item.TryGetProperty(field, out var number) || number.ValueKind == JsonValueKind.Null) return null;
        if (number.ValueKind != JsonValueKind.Number || !number.TryGetInt32(out var value) || value <= 0)
            throw Invalid(field);
        return value;
    }

    private static string? Text(JsonElement item, string field)
    {
        if (!item.TryGetProperty(field, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : throw Invalid(field);
    }

    internal static TrackingException Invalid(string field) => new(422, "validation_error", field);
}

internal sealed record ReferencePatch(TaskReferenceInput[] Add, Guid[] Remove)
{
    internal const int Limit = 50;

    internal static ReferencePatch Parse(JsonElement? body)
    {
        if (body is null || body.Value.ValueKind == JsonValueKind.Null) return new([], []);
        JsonElement add = default, remove = default;
        if (body.Value.ValueKind == JsonValueKind.Array) add = body.Value;
        else if (body.Value.ValueKind == JsonValueKind.Object)
        {
            TaskReferenceInput.CheckFields(body.Value, ["add", "remove"]);
            body.Value.TryGetProperty("add", out add);
            body.Value.TryGetProperty("remove", out remove);
        }
        else throw TaskReferenceInput.Invalid("references");

        if (Count(add) + Count(remove) > Limit) throw TaskReferenceInput.Invalid("references");
        var additions = add.ValueKind == JsonValueKind.Array ? add.EnumerateArray().Select(TaskReferenceInput.Parse)
            .OrderBy(x => x.Kind, StringComparer.Ordinal).ThenBy(x => x.IdentityKey(), StringComparer.Ordinal)
            .ThenBy(x => x.Permalink == null).ThenBy(x => x.Permalink, StringComparer.Ordinal)
            .DistinctBy(x => (x.Kind, x.IdentityKey())).ToArray() : [];
        var removals = remove.ValueKind == JsonValueKind.Array ? remove.EnumerateArray()
            .Select(x => x.ValueKind == JsonValueKind.String && x.TryGetGuid(out var id) && id != Guid.Empty
                ? id : throw TaskReferenceInput.Invalid("references.remove"))
            .Distinct().Order().ToArray() : [];
        return new(additions, removals);
    }

    private static int Count(JsonElement list) => list.ValueKind switch
    {
        JsonValueKind.Undefined => 0,
        JsonValueKind.Array => list.GetArrayLength(),
        _ => throw TaskReferenceInput.Invalid("references")
    };
}
