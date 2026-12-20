using System.Text.Json;
using Cairn.Server.Data;
using Cairn.Server.Projects;
using Microsoft.EntityFrameworkCore;

namespace Cairn.Server.Identity;

public sealed record TaskListColumnPreference(string Key, bool Visible, bool Locked);

public sealed record TaskListPreferenceView(
    IReadOnlyList<TaskListColumnPreference> Columns,
    int PageSize,
    DateTimeOffset? UpdatedAt);

public sealed class UserPreferenceService(CairnDbContext db, TimeProvider clock)
{
    public const string TasksListKey = "tasks.list.v1";
    public const int DefaultPageSize = 20;

    private static readonly int[] AllowedPageSizes = [10, 20, 50];

    private static readonly (string Key, bool DefaultVisible, bool Locked)[] ColumnCatalog =
    [
        ("title", true, true),
        ("latestProgress", true, false),
        ("tags", true, false),
        ("project", true, false),
        ("status", true, false),
        ("assignee", true, false),
        ("workload", true, false),
        ("plannedStartDate", true, false),
        ("dueDate", true, false),
        ("createdAt", false, false),
        ("updatedAt", false, false)
    ];

    private static readonly Dictionary<string, (bool DefaultVisible, bool Locked)> CatalogMap =
        ColumnCatalog.ToDictionary(c => c.Key, c => (c.DefaultVisible, c.Locked), StringComparer.Ordinal);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<TaskListPreferenceView> GetTasksListAsync(Guid userId, CancellationToken ct)
    {
        var row = await db.UserPreferences.AsNoTracking()
            .SingleOrDefaultAsync(p => p.UserId == userId && p.PreferenceKey == TasksListKey, ct);
        if (row is null)
            return DefaultView();
        return ParseStored(row.ValueJson, row.UpdatedAt);
    }

    public async Task<TaskListPreferenceView> ResetTasksListAsync(Guid userId, CancellationToken ct)
    {
        await db.UserPreferences
            .Where(p => p.UserId == userId && p.PreferenceKey == TasksListKey)
            .ExecuteDeleteAsync(ct);
        return DefaultView();
    }

    public async Task<TaskListPreferenceView> SaveTasksListAsync(Guid userId, JsonElement body, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object)
            throw new TrackingException(400, "invalid_request");

        var seenProps = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prop in body.EnumerateObject())
        {
            if (!seenProps.Add(prop.Name) || prop.Name is not ("columns" or "pageSize" or "reset"))
                throw new TrackingException(400, "invalid_request", prop.Name);
        }

        if (body.TryGetProperty("reset", out var resetProp))
        {
            if (resetProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw Invalid("reset");
            if (resetProp.GetBoolean())
                return await ResetTasksListAsync(userId, ct);
        }

        if (!body.TryGetProperty("columns", out var columnsProp) || columnsProp.ValueKind != JsonValueKind.Array)
            throw Invalid("columns");

        var requested = new List<(string Key, bool Visible)>();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in columnsProp.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                throw Invalid("columns");
            string? key = null;
            bool? visible = null;
            foreach (var prop in item.EnumerateObject())
            {
                if (prop.Name == "key")
                {
                    if (prop.Value.ValueKind != JsonValueKind.String) throw Invalid("columns");
                    key = prop.Value.GetString();
                }
                else if (prop.Name == "visible")
                {
                    if (prop.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Invalid("columns");
                    visible = prop.Value.GetBoolean();
                }
                else if (prop.Name == "locked")
                {
                    if (prop.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Invalid("columns");
                }
                else
                {
                    throw Invalid("columns");
                }
            }
            if (string.IsNullOrEmpty(key) || !CatalogMap.ContainsKey(key) || visible is null || !seenKeys.Add(key))
                throw Invalid("columns");
            requested.Add((key, visible.Value));
        }

        int? requestedPageSize = null;
        if (body.TryGetProperty("pageSize", out var pageSizeProp) && pageSizeProp.ValueKind != JsonValueKind.Null)
        {
            if (pageSizeProp.ValueKind != JsonValueKind.Number || !pageSizeProp.TryGetInt32(out var size)
                || !AllowedPageSizes.Contains(size))
                throw Invalid("pageSize");
            requestedPageSize = size;
        }

        var normalizedColumns = NormalizeColumns(requested);
        var now = clock.GetUtcNow();

        return await TrackingWrite.ExecuteAsync(db, async token =>
        {
            var existing = await db.UserPreferences
                .SingleOrDefaultAsync(p => p.UserId == userId && p.PreferenceKey == TasksListKey, token);
            var effectivePageSize = requestedPageSize
                ?? (existing is null ? DefaultPageSize : ParseStored(existing.ValueJson, existing.UpdatedAt).PageSize);
            var stored = new StoredTasksListPreference(
                normalizedColumns.Select(c => new StoredColumn(c.Key, c.Visible)).ToArray(),
                effectivePageSize);
            var json = JsonSerializer.Serialize(stored, JsonOptions);

            if (existing is null)
            {
                db.UserPreferences.Add(new UserPreference
                {
                    UserId = userId,
                    PreferenceKey = TasksListKey,
                    ValueJson = json,
                    UpdatedAt = now
                });
            }
            else
            {
                existing.ValueJson = json;
                existing.UpdatedAt = now;
            }

            return new TaskListPreferenceView(normalizedColumns, effectivePageSize, now);
        }, ct);
    }

    private static TaskListPreferenceView DefaultView() =>
        new(ColumnCatalog.Select(c => new TaskListColumnPreference(c.Key, c.DefaultVisible, c.Locked)).ToArray(),
            DefaultPageSize,
            null);

    private static TaskListPreferenceView ParseStored(string valueJson, DateTimeOffset updatedAt)
    {
        try
        {
            var parsed = JsonSerializer.Deserialize<StoredTasksListPreference>(valueJson, JsonOptions);
            if (parsed is null)
                return DefaultView();
            var pageSize = AllowedPageSizes.Contains(parsed.PageSize) ? parsed.PageSize : DefaultPageSize;
            var raw = new List<(string Key, bool Visible)>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (parsed.Columns is not null)
            {
                foreach (var col in parsed.Columns)
                {
                    if (!string.IsNullOrEmpty(col.Key) && CatalogMap.ContainsKey(col.Key) && seen.Add(col.Key))
                        raw.Add((col.Key, col.Visible));
                }
            }
            return new TaskListPreferenceView(NormalizeColumns(raw), pageSize, updatedAt);
        }
        catch (JsonException)
        {
            return DefaultView();
        }
    }

    private static IReadOnlyList<TaskListColumnPreference> NormalizeColumns(IEnumerable<(string Key, bool Visible)> input)
    {
        var result = new List<TaskListColumnPreference>(ColumnCatalog.Length)
        {
            new("title", true, true)
        };
        var seen = new HashSet<string>(StringComparer.Ordinal) { "title" };
        foreach (var (key, visible) in input)
        {
            if (key == "title" || !CatalogMap.TryGetValue(key, out var meta) || !seen.Add(key))
                continue;
            result.Add(new TaskListColumnPreference(key, meta.Locked || visible, meta.Locked));
        }
        foreach (var (key, defaultVisible, locked) in ColumnCatalog)
        {
            if (seen.Add(key))
                result.Add(new TaskListColumnPreference(key, defaultVisible, locked));
        }
        return result;
    }

    private static TrackingException Invalid(string field) => new(422, "validation_error", field);

    private sealed record StoredColumn(string Key, bool Visible);
    private sealed record StoredTasksListPreference(StoredColumn[]? Columns, int PageSize);
}
