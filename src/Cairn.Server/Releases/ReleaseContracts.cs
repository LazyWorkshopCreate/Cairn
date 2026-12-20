using System.Text.Json.Serialization;

namespace Cairn.Server.Releases;

public sealed record ReleaseCommandResult(Guid ProjectId, Guid ReleaseId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ResultId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? VoidId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? SupersedesId,
    [property: JsonIgnore] int StatusCode)
{
    [JsonIgnore] public string UrlOrigin { get; init; } = "";
    public string WebUrl => UrlOrigin + ReleaseFacts.WebUrl(ProjectId, ReleaseId, ResultId);

}

internal sealed record ReleaseName(string Component, string Version, Guid? SiteId)
{
    public string ComponentKey => Component.ToLowerInvariant();
}

internal sealed record AttemptFacts(string Action, string Outcome, string? CiUrl, string? Note, Guid? RollbackToReleaseId);

internal sealed record NewAttempt(string Environment, DateTimeOffset OccurredAt, string? AttemptKey,
    Guid? ReplacesVoidId, AttemptFacts Facts)
{
    public string EnvironmentKey => Environment.ToLowerInvariant();
}

internal sealed record AttemptCorrection(string CorrectionReason, AttemptFacts Facts);
