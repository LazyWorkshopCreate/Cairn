
namespace Cairn.Server.Indexing;

public static class IndexWorkerPolicy
{
    public const int DefaultMaxAttempts = 5;

    public static int GetMaxAttempts(IConfiguration configuration) =>
        Math.Clamp(configuration.GetValue("Indexing:MaxAttempts", DefaultMaxAttempts), 1, 20);

    public static bool HasModelApiKey(IConfiguration configuration, IServiceProvider? services = null) =>
        services?.GetService<Vault.VaultPolicy>()?.Current.Source is null or "Legacy" &&
        !string.IsNullOrWhiteSpace(configuration["DeepSeek:ApiKey"]);

    public static string ClassifyError(Exception exception) => exception switch
    {
        DeepSeekSummaryException deepSeek => deepSeek.ErrorCode,
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests } => "model_rate_limited",
        HttpRequestException => "model_unavailable",
        FileNotFoundException => "blob_missing",
        InvalidOperationException => "model_invalid_or_unconfigured",
        _ => "index_error"
    };

    public static int RetryDelaySeconds(int attempt) =>
        Math.Min(300, 5 * (1 << Math.Min(attempt, 6)));

    internal static ContentSecurityAssessment RetainKnownHighRisk(ContentSecurityAssessment scan,
        string knownRisk, string[] knownCategories, string? knownFindings)
    {
        if (knownRisk != ContentSecurityScanner.RiskHigh) return scan;
        return new(ContentSecurityScanner.RiskHigh,
            scan.Categories.Concat(knownCategories).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            scan.Findings.Concat(ContentSecurityAssessment.DeserializeFindings(knownFindings)).Distinct()
                .Take(2 * ContentSecurityScanner.MaxFindings).ToArray());
    }

    public static string ResolveGenerationState(FileIndexState? state, string? lastErrorCode, bool generated, bool scannedHighRisk = false)
    {
        if (generated) return "complete";
        if (lastErrorCode is "empty_text" or FileSearchChunkMaintenance.NoChunksErrorCode
            || state == FileIndexState.Complete && scannedHighRisk && lastErrorCode is null)
            return "empty";
        if (state == FileIndexState.Complete && lastErrorCode == "model_not_configured") return "unconfigured";
        if (state == FileIndexState.Complete && lastErrorCode is not null) return "failed";
        return lastErrorCode is not null ? "retrying" : "pending";
    }
}
