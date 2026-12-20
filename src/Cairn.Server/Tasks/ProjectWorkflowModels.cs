using System.Text.Json.Serialization;

namespace Cairn.Server.Tasks;

public sealed record WorkflowStateDefinition(
    string Key,
    string Name,
    string Category,
    string Color,
    int SortOrder);

public sealed record WorkflowTransitionDefinition(
    string From,
    string To,
    bool RequireNote,
    string[] AllowedRoles,
    string? Label = null);

public sealed record WorkflowDefinition(
    int SchemaVersion,
    string InitialStatus,
    WorkflowStateDefinition[] States,
    WorkflowTransitionDefinition[] Transitions)
{
    public WorkflowStateDefinition? FindState(string key) =>
        States.FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.Ordinal));

    public WorkflowTransitionDefinition? FindTransition(string from, string to) =>
        Transitions.FirstOrDefault(t => string.Equals(t.From, from, StringComparison.Ordinal)
            && string.Equals(t.To, to, StringComparison.Ordinal));

    public static bool IsOpenCategory(string category) => category is "todo" or "in_progress";
    public static bool IsClosedCategory(string category) => category is "done" or "canceled";
}

public sealed record EffectiveProjectWorkflow(
    Guid ProjectId,
    string Mode,
    string? PresetKey,
    string SourceKind,
    Guid? SourceProjectId,
    string? SourceProjectName,
    long Version,
    string Etag,
    WorkflowDefinition Definition);

public sealed record AllowedTransitionView(
    string To,
    string Name,
    string Category,
    string Color,
    bool RequireNote,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Label);

public sealed record ProjectWorkflowSummaryView(
    string Mode,
    string SourceKind,
    Guid? SourceProjectId,
    string InitialStatus,
    WorkflowStateDefinition[] States);

public sealed record WorkflowPresetInfo(
    string Key,
    string Name,
    string Description,
    WorkflowDefinition Definition);
