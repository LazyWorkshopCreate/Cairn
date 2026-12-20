using System.Text.RegularExpressions;
using Cairn.Server.Projects;

namespace Cairn.Server.Tasks;

public static partial class ProjectWorkflowValidator
{
    public const int MinStates = 2;
    public const int MaxStates = 12;
    public const int MaxTransitions = 132;

    public static readonly string[] ValidCategories = ["todo", "in_progress", "done", "canceled"];
    public static readonly string[] ValidColors = ["gray", "blue", "amber", "purple", "green", "red"];
    public static readonly string[] ValidRoles = ["any_writer", "assignee_only", "project_admin", "project_owner", "platform_admin"];

    [GeneratedRegex("^[a-z][a-z0-9_]{1,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex StatusKeyRegex();

    public static bool IsValidStatusKey(string? key) =>
        !string.IsNullOrEmpty(key) && StatusKeyRegex().IsMatch(key);

    public static (WorkflowDefinition? Normalized, string[] Errors) ValidateAndNormalize(WorkflowDefinition? raw)
    {
        var errors = new List<string>();
        if (raw is null)
            return (null, ["Workflow definition is required."]);

        if (raw.SchemaVersion != 1)
            errors.Add("schemaVersion must be 1.");

        var rawStates = raw.States ?? [];
        if (rawStates.Length is < MinStates or > MaxStates)
            errors.Add($"states must contain between {MinStates} and {MaxStates} entries.");

        var statesByKey = new Dictionary<string, WorkflowStateDefinition>(StringComparer.Ordinal);
        var normalizedStates = new List<WorkflowStateDefinition>(rawStates.Length);

        for (var i = 0; i < rawStates.Length; i++)
        {
            var s = rawStates[i];
            if (s is null)
            {
                errors.Add($"states[{i}] cannot be null.");
                continue;
            }

            var key = s.Key?.Trim() ?? string.Empty;
            if (!IsValidStatusKey(key))
                errors.Add($"states[{i}].key '{key}' must match ^[a-z][a-z0-9_]{{1,31}}$.");
            else if (statesByKey.ContainsKey(key))
                errors.Add($"Duplicate state key '{key}'.");

            var name = s.Name?.Trim() ?? string.Empty;
            if (name.Length == 0 || name.EnumerateRunes().Count() > 24
                || name.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
            {
                errors.Add($"states[{i}].name must be a single line between 1 and 24 characters.");
            }

            var category = s.Category?.Trim() ?? string.Empty;
            if (!ValidCategories.Contains(category, StringComparer.Ordinal))
                errors.Add($"states[{i}].category '{category}' must be one of: todo, in_progress, done, canceled.");

            var color = string.IsNullOrWhiteSpace(s.Color) ? DefaultColor(category) : s.Color.Trim();
            if (!ValidColors.Contains(color, StringComparer.Ordinal))
                errors.Add($"states[{i}].color '{color}' must be one of: gray, blue, amber, purple, green, red.");

            if (IsValidStatusKey(key) && !statesByKey.ContainsKey(key))
            {
                var normalized = new WorkflowStateDefinition(key, name, category, color, s.SortOrder);
                statesByKey[key] = normalized;
                normalizedStates.Add(normalized);
            }
        }

        var initialStatus = raw.InitialStatus?.Trim() ?? string.Empty;
        if (!statesByKey.TryGetValue(initialStatus, out var initState))
        {
            errors.Add($"initialStatus '{initialStatus}' must reference an existing state.");
        }
        else if (!WorkflowDefinition.IsOpenCategory(initState.Category))
        {
            errors.Add($"initialStatus '{initialStatus}' must belong to an open category (todo or in_progress).");
        }

        var doneStates = normalizedStates
            .Where(s => s.Category == "done")
            .Select(s => s.Key)
            .ToHashSet(StringComparer.Ordinal);
        if (doneStates.Count == 0)
            errors.Add("Workflow must define at least one state with category 'done'.");

        var rawTransitions = raw.Transitions ?? [];
        if (rawTransitions.Length is < 1 or > MaxTransitions)
            errors.Add($"transitions must contain between 1 and {MaxTransitions} edges.");

        var edgeKeys = new HashSet<(string From, string To)>();
        var normalizedTransitions = new List<WorkflowTransitionDefinition>(rawTransitions.Length);
        var adjacency = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        for (var i = 0; i < rawTransitions.Length; i++)
        {
            var t = rawTransitions[i];
            if (t is null)
            {
                errors.Add($"transitions[{i}] cannot be null.");
                continue;
            }

            var from = t.From?.Trim() ?? string.Empty;
            var to = t.To?.Trim() ?? string.Empty;
            if (!statesByKey.ContainsKey(from))
                errors.Add($"transitions[{i}].from '{from}' does not exist in states.");
            if (!statesByKey.ContainsKey(to))
                errors.Add($"transitions[{i}].to '{to}' does not exist in states.");
            if (string.Equals(from, to, StringComparison.Ordinal))
                errors.Add($"transitions[{i}] cannot be a self-transition ('{from}' -> '{to}').");
            if (!edgeKeys.Add((from, to)))
                errors.Add($"Duplicate transition '{from}' -> '{to}'.");

            var rolesRaw = t.AllowedRoles is { Length: > 0 } ? t.AllowedRoles : ["any_writer"];
            var roles = rolesRaw.Select(r => r?.Trim() ?? string.Empty).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (roles.Length == 0 || roles.Any(r => !ValidRoles.Contains(r, StringComparer.Ordinal)))
                errors.Add($"transitions[{i}].allowedRoles contains an invalid role.");

            string? label = null;
            if (!string.IsNullOrWhiteSpace(t.Label))
            {
                label = t.Label.Trim();
                if (label.EnumerateRunes().Count() > 24 || label.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
                    errors.Add($"transitions[{i}].label must be a single line up to 24 characters.");
            }

            if (statesByKey.ContainsKey(from) && statesByKey.ContainsKey(to) && !string.Equals(from, to, StringComparison.Ordinal))
            {
                normalizedTransitions.Add(new WorkflowTransitionDefinition(from, to, t.RequireNote, roles, label));
                if (!adjacency.TryGetValue(from, out var list))
                {
                    list = [];
                    adjacency[from] = list;
                }
                list.Add(to);
            }
        }

        if (errors.Count == 0)
        {
            // Every open state must have at least one outgoing transition.
            foreach (var state in normalizedStates.Where(s => WorkflowDefinition.IsOpenCategory(s.Category)))
            {
                if (!adjacency.TryGetValue(state.Key, out var outs) || outs.Count == 0)
                    errors.Add($"Open state '{state.Key}' must have at least one outgoing transition.");
            }

            // BFS reachability from initialStatus to at least one 'done' state.
            var visited = new HashSet<string>(StringComparer.Ordinal) { initialStatus };
            var queue = new Queue<string>();
            queue.Enqueue(initialStatus);
            var reachesDone = false;
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                if (doneStates.Contains(current))
                {
                    reachesDone = true;
                    break;
                }
                if (adjacency.TryGetValue(current, out var nexts))
                {
                    foreach (var next in nexts)
                    {
                        if (visited.Add(next))
                            queue.Enqueue(next);
                    }
                }
            }
            if (!reachesDone)
                errors.Add($"No transition path reaches any 'done' state from initialStatus '{initialStatus}'.");
        }

        if (errors.Count > 0)
            return (null, errors.ToArray());

        var orderedStates = normalizedStates
            .OrderBy(s => s.SortOrder)
            .ThenBy(s => s.Key, StringComparer.Ordinal)
            .ToArray();
        var orderedTransitions = normalizedTransitions
            .OrderBy(t => t.From, StringComparer.Ordinal)
            .ThenBy(t => t.To, StringComparer.Ordinal)
            .ToArray();
        return (new WorkflowDefinition(1, initialStatus, orderedStates, orderedTransitions), []);
    }

    public static WorkflowDefinition ValidateOrThrow(WorkflowDefinition? raw)
    {
        var (normalized, errors) = ValidateAndNormalize(raw);
        if (normalized is null)
            throw new TrackingException(422, "invalid_workflow", "definition", "Workflow definition is invalid.", new { errors });
        return normalized;
    }

    private static string DefaultColor(string category) => category switch
    {
        "in_progress" => "blue",
        "done" => "green",
        _ => "gray"
    };
}
