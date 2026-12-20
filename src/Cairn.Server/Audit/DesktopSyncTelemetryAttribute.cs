namespace Cairn.Server.Audit;

[AttributeUsage(AttributeTargets.Method)]
internal sealed class DesktopSyncTelemetryAttribute(bool acceptsResume = false) : Attribute
{
    private const string PhaseHeader = "X-Cairn-Sync-Phase";

    public string? ReadPhase(HttpRequest request)
    {
        var values = request.Headers[PhaseHeader];
        if (values.Count != 1) return null;

        return values[0] switch
        {
            "initial" => "initial",
            "incremental" => "incremental",
            "initial_resume" when acceptsResume => "initial_resume",
            "incremental_resume" when acceptsResume => "incremental_resume",
            _ => null
        };
    }
}
