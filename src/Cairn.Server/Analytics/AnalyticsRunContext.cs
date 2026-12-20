using System.Security.Cryptography;
using System.Text.Json;
using Cairn.Server.Projects;
using Microsoft.AspNetCore.DataProtection;

namespace Cairn.Server.Analytics;

public sealed record ReportRunBinding(Guid ViewerId, string ScopeKey, DateOnly BusinessDate,
    AnalyticsRange? Range, string Fingerprint, Guid? ReportId, long? DefinitionVersion, JsonElement? TemporarySpec);
public sealed record DrillPageBinding(string QueryHash, Guid AfterId, long? AfterVersion = null);

public sealed class AnalyticsRunContext(IDataProtectionProvider keys)
{
    private readonly IDataProtector runs = keys.CreateProtector("Knowledge.Analytics.Run.v1");
    private readonly IDataProtector pages = keys.CreateProtector("Knowledge.Analytics.DrillPage.v1");

    public string Issue(ReportRunBinding run) => runs.Protect(JsonSerializer.Serialize(run));
    public ReportRunBinding Read(string token) => Unprotect<ReportRunBinding>(runs, token, "runContext");
    public string Page(string queryHash, Guid id, long? version = null) =>
        pages.Protect(JsonSerializer.Serialize(new DrillPageBinding(queryHash, id, version)));
    public (Guid Id, long? Version)? After(string? cursor, string queryHash)
    {
        if (cursor is null) return null;
        var page = Unprotect<DrillPageBinding>(pages, cursor, "cursor");
        if (page.QueryHash != queryHash) throw new TrackingException(400, "invalid_cursor", "cursor");
        return (page.AfterId, page.AfterVersion);
    }

    private static T Unprotect<T>(IDataProtector protector, string token, string field) where T : class
    {
        try
        {
            if (token.Length is 0 or > 1_048_576) throw new FormatException();
            return JsonSerializer.Deserialize<T>(protector.Unprotect(token)) ?? throw new FormatException();
        }
        catch (Exception e) when (e is CryptographicException or FormatException or JsonException)
        {
            throw new TrackingException(400, field == "cursor" ? "invalid_cursor" : "invalid_run_context", field);
        }
    }
}
