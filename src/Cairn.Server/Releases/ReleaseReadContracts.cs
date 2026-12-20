namespace Cairn.Server.Releases;

public sealed record ReleaseListOptions(string? Component = null, string? Version = null,
    bool IncludeDescendants = true, bool IncludeVoided = false, string? Cursor = null, int? Limit = null);

public sealed record ReleaseEnvironmentSummary(string Environment, string Action, string Outcome, DateTimeOffset OccurredAt);

public record ReleaseSummary
{
    public Guid ReleaseId { get; init; }
    public Guid ProjectId { get; init; }
    public required string ProjectName { get; init; }
    public required string Component { get; init; }
    public required string Version { get; init; }
    public Guid? SiteId { get; init; }
    public string? SiteTitle { get; init; }
    public bool SiteRestricted { get; init; }
    public DateTimeOffset RegisteredAt { get; init; }
    public Guid RegisteredBy { get; init; }
    public string? RegisteredByDisplayName { get; init; }
    public required string Channel { get; init; }
    public string? ClientId { get; init; }
    public DateTimeOffset? VoidedAt { get; init; }
    public Guid? VoidedBy { get; init; }
    public string? VoidedByDisplayName { get; init; }
    public string? VoidReason { get; init; }
    public long LastEntrySeq { get; init; }
    public IReadOnlyList<ReleaseEnvironmentSummary> LatestEnvironments { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore] public string UrlOrigin { get; init; } = "";
    public string WebUrl => UrlOrigin + ReleaseFacts.WebUrl(ProjectId, ReleaseId);
}

public sealed record LinkedReleaseTask(Guid TaskId, Guid ProjectId, string ProjectName, string Title,
    string Status, Guid? AssigneeId, string AssigneeDisplayName, DateOnly? DueDate, string WebUrl,
    bool LinksWholeRelease, Guid[] ResultIds);

public sealed record ReleaseDetail : ReleaseSummary
{
    [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
    public ReleaseDetail(ReleaseSummary summary, IReadOnlyList<ReleaseEntryView> latestResults,
        IReadOnlyList<LinkedReleaseTask> linkedTasks, int totalLinkedTasks, string? nextTaskCursor) : base(summary)
    {
        LatestResults = latestResults;
        LinkedTasks = linkedTasks;
        TotalLinkedTasks = totalLinkedTasks;
        NextTaskCursor = nextTaskCursor;
    }

    public IReadOnlyList<ReleaseEntryView> LatestResults { get; }
    public IReadOnlyList<LinkedReleaseTask> LinkedTasks { get; }
    public int TotalLinkedTasks { get; }
    public string? NextTaskCursor { get; }
}

public sealed class ReleaseEntryView
{
    public Guid EntryId { get; init; }
    public Guid? ResultId => Kind == "result" ? EntryId : null;
    public Guid ProjectId { get; init; }
    public Guid ReleaseId { get; init; }
    public required string Kind { get; init; }
    public long Seq { get; init; }
    public Guid ActorId { get; init; }
    public string? ActorDisplayName { get; init; }
    public required string Channel { get; init; }
    public string? ClientId { get; init; }
    public DateTimeOffset RecordedAt { get; init; }
    public string? Environment { get; init; }
    public string? Action { get; init; }
    public string? Outcome { get; init; }
    public DateTimeOffset? OccurredAt { get; init; }
    public string? CiUrl { get; init; }
    public string? Note { get; init; }
    public Guid? RollbackToReleaseId { get; init; }
    public string? AttemptKey { get; init; }
    public Guid? SupersedesId { get; init; }
    public string? CorrectionReason { get; init; }
    public Guid? ReplacesVoidId { get; init; }
    public long? RootSeq { get; init; }
    public bool IsVoided { get; init; }
    public bool IsSuperseded { get; init; }
    public bool IsEffective { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public string UrlOrigin { get; init; } = "";
    public string WebUrl => UrlOrigin + ReleaseFacts.WebUrl(ProjectId, ReleaseId, ResultId);
}
